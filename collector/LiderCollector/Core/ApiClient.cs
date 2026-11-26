using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace LiderCollector.Core;

/// <summary>
/// HTTPS client for communicating with the Lider IT ONE server.
///
/// SSL IS ALWAYS VERIFIED.  Custom CA support is provided for internal PKI —
/// the root CA cert is loaded and added to the validation chain.  There is no
/// bypass flag and no code path that disables certificate validation.
/// </summary>
public sealed class ApiClient : IDisposable
{
    private readonly CollectorConfig _config;
    private readonly SecureStorage _secure;
    private readonly ILogger<ApiClient> _log;
    private HttpClient? _http;

    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public ApiClient(CollectorConfig config, SecureStorage secure, ILogger<ApiClient> log)
    {
        _config = config;
        _secure = secure;
        _log = log;
    }

    // ── Enrollment ────────────────────────────────────────────────────────────

    public async Task<EnrollResponse?> EnrollAsync(string enrollToken,
        DeviceIdentity.IdentityPayload identity, CancellationToken ct = default)
    {
        var body = new
        {
            enroll_token = enrollToken,
            hostname = identity.Hostname,
            version = AppVersion.Current,
            identifiers = BuildIdentifiers(identity),
        };

        var resp = await PostAsync<EnrollResponse>("enroll", body, authorized: false, ct);
        if (resp?.ApiKey != null)
        {
            _secure.Set("api_key", resp.ApiKey);
            _log.LogInformation("Enrollment successful. Collector ID={Id}", resp.CollectorId);
        }
        return resp;
    }

    // ── Rollout (no API key yet; used by RolloutEnrollment) ──────────────────────

    /// <summary>One step of a rolled-out enrolment ("claim" or "poll"). Request bodies are never logged.</summary>
    public async Task<(RolloutResponse? Response, System.Net.HttpStatusCode Status, TimeSpan? RetryAfter)> RolloutAsync(string step, object body, CancellationToken ct = default)
    {
        LastRetryAfter = null;
        var (response, status) = await PostAsyncWithStatus<RolloutResponse>("rollout/" + step, body, authorized: false, ct);
        return (response, status, LastRetryAfter);
    }

    // ── Heartbeat ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Sends a heartbeat and returns the status.
    ///
    /// <list type="table">
    /// <item><term>Ok</term><description>Heartbeat accepted; response payload included.</description></item>
    /// <item><term>TransientFailure</term><description>Network error, server error, or a 401 with no explicit revocation
    ///   signal. Credentials are preserved; the caller should retry with backoff.</description></item>
    /// <item><term>ExplicitRevocation</term><description>Server confirmed this API key is revoked (401 with
    ///   <c>re_enroll_required:true</c>, or HTTP 410). The caller must wipe credentials and re-enroll.</description></item>
    /// </list>
    /// </summary>
    /// <summary>Set by the worker: the DLP source states (no event content) sent with every heartbeat while DLP is on.</summary>
    public Func<object?>? DlpStatusProvider { get; set; }

    /// <summary>Set by the worker: offline queue depth, age, last good flush, last fixed error code and a health state (no payload content).</summary>
    public Func<object?>? QueueStatusProvider { get; set; }

    public async Task<(CheckinResponse? Response, HeartbeatStatus Status)> CheckinAsync(
        DeviceIdentity.IdentityPayload identity, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["hostname"] = identity.Hostname,
            ["version"] = _config.AgentVersion,
            ["update_channel"] = _config.UpdateChannel,
            ["status"] = "online",
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        try { if (DlpStatusProvider?.Invoke() is { } dlp) body["dlp_status"] = dlp; } catch { /* informational only */ }
        try { if (QueueStatusProvider?.Invoke() is { } qs) body["queue_status"] = qs; } catch { /* informational only */ }
        var (resp, httpStatus) = await PostAsyncWithStatus<CheckinResponse>("checkin", body, authorized: true, ct);

        if (httpStatus == System.Net.HttpStatusCode.OK)
            return (resp, HeartbeatStatus.Ok);

        // HTTP 410 Gone = unconditional revocation (server explicitly decommissioned the collector)
        if (httpStatus == System.Net.HttpStatusCode.Gone)
            return (null, HeartbeatStatus.ExplicitRevocation);

        // HTTP 401 = need to inspect body: re_enroll_required distinguishes revocation from transient auth failure
        if (httpStatus == System.Net.HttpStatusCode.Unauthorized)
        {
            if (resp?.ReEnrollRequired == true)
                return (null, HeartbeatStatus.ExplicitRevocation);
            return (null, HeartbeatStatus.TransientFailure);
        }

        if (httpStatus == System.Net.HttpStatusCode.TooManyRequests) return (null, HeartbeatStatus.ServerBusy);

        return (null, HeartbeatStatus.TransientFailure);
    }

    //── Inventory ─────────────────────────────────────────────────────────────

    public async Task<bool> SendInventoryAsync(object inventoryPayload, CancellationToken ct = default)
    {
        var result = await PostAsync<ApiResult>("inventory", inventoryPayload, authorized: true, ct);
        return result?.Success == true;
    }

    /// <summary>
    /// Like <see cref="SendInventoryAsync"/> but returns the server's whole answer, including the delta-sync block
    /// (null = request failed). <c>Sync</c> is null when the server is older than delta sync.
    /// </summary>
    public async Task<ApiResult?> SendInventoryDetailedAsync(object inventoryPayload, CancellationToken ct = default)
    {
        var result = await PostAsync<ApiResult>("inventory", inventoryPayload, authorized: true, ct);
        return result?.Success == true ? result : null;
    }

    // ── Events ────────────────────────────────────────────────────────────────

    /// <summary>Sends one queued item and tells the flusher WHY it failed (429 is not a failure of the item).</summary>
    public async Task<(SendOutcome Outcome, TimeSpan? RetryAfter)> SendQueuedAsync(string endpoint, object payload, CancellationToken ct = default)
    {
        var (result, status) = await PostAsyncWithStatus<ApiResult>(endpoint is "inventory" or "dlp-events" ? endpoint : "events", payload, authorized: true, ct);
        if (status == System.Net.HttpStatusCode.TooManyRequests) return (SendOutcome.RateLimited, LastRetryAfter);
        return (result?.Success == true ? SendOutcome.Ok : SendOutcome.Failed, null);
    }

    /// <summary>Delivers a batch of DLP events (metadata only). 429 is reported as RateLimited, not as a failure of the events.</summary>
    public async Task<SendOutcome> SendDlpEventsAsync(IReadOnlyList<LiderCollector.Dlp.DlpEvent> events, CancellationToken ct = default)
        => (await SendQueuedAsync("dlp-events", new { events = events.Select(e => e.ToWire()).ToList() }, ct)).Outcome;

    /// <summary>Retry-After of the last rate-limited response (seconds form only), else null.</summary>
    public TimeSpan? LastRetryAfter { get; private set; }

    public async Task<bool> SendEventsAsync(object eventsPayload, CancellationToken ct = default)
    {
        var result = await PostAsync<ApiResult>("events", eventsPayload, authorized: true, ct);
        return result?.Success == true;
    }

    // ── Low-level helpers ─────────────────────────────────────────────────────

    // ── Self-update (manifest, package, reports) ─────────────────────────────────
    // The package is fetched ONLY from this server's own endpoint; the manifest's download_url is ignored on purpose.

    private HttpRequestMessage AuthorizedGet(string endpoint)
    {
        string? key = _secure.Get("api_key");
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("No API key — collector not enrolled.");
        var req = new HttpRequestMessage(HttpMethod.Get, $"{_config.ServerUrl.TrimEnd('/')}/api/v1/collector/{endpoint}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return req;
    }

    /// <summary>Self-update is offered over HTTPS only: no allow_http exception exists for it (the package is signed, but the manifest and the channel must not be spoofable either).</summary>
    internal bool ServerIsHttps => LiderCollector.Update.UpdateTransport.IsHttps(_config.ServerUrl);

    /// <summary>HTTP status of the last update/manifest or update/package answer (0 = none yet); lets the coordinator tell a busy server (429/5xx) from "no update".</summary>
    internal int LastUpdateHttpStatus { get; private set; }

    internal async Task<LiderCollector.Update.UpdateManifestDto?> GetUpdateManifestAsync(CancellationToken ct)
    {
        using var resp = await GetOrCreateClient().SendAsync(AuthorizedGet("update/manifest"), ct);
        LastUpdateHttpStatus = (int)resp.StatusCode; LastRetryAfter = resp.Headers.RetryAfter?.Delta;
        if (resp.StatusCode == System.Net.HttpStatusCode.NoContent || !resp.IsSuccessStatusCode) return null;
        string json = await resp.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<LiderCollector.Update.UpdateManifestDto>(json);
    }

    /// <summary>Streams the package to <paramref name="destPath"/>; refuses anything that is not exactly the announced size.</summary>
    internal async Task<bool> DownloadUpdatePackageAsync(string destPath, long expectedSize, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromMinutes(20));
        using var resp = await GetOrCreateClient().SendAsync(AuthorizedGet("update/package"), HttpCompletionOption.ResponseHeadersRead, cts.Token);
        LastUpdateHttpStatus = (int)resp.StatusCode; LastRetryAfter = resp.Headers.RetryAfter?.Delta;
        if (!resp.IsSuccessStatusCode) { _log.LogWarning("update/package → HTTP {S}", (int)resp.StatusCode); return false; }
        if (resp.Content.Headers.ContentLength is long cl && cl != expectedSize) return false;
        long total = 0;
        await using (var src = await resp.Content.ReadAsStreamAsync(cts.Token))
        await using (var dst = File.Create(destPath))
        {
            var buf = new byte[81920]; int n;
            while ((n = await src.ReadAsync(buf, cts.Token)) > 0)
            {
                total += n; if (total > expectedSize) { return false; }
                await dst.WriteAsync(buf.AsMemory(0, n), cts.Token);
            }
        }
        if (total == expectedSize) return true;
        try { File.Delete(destPath); } catch { /* cosmetic */ }
        return false;
    }

    internal async Task ReportUpdateProgressAsync(string version, string status, string? fromVersion, CancellationToken ct)
        => await PostAsync<object>("update/progress", new { manifest_version = version, status, from_version = fromVersion }, authorized: true, ct);

    internal async Task ReportUpdateCompleteAsync(string version, string status, string? fromVersion, string? toVersion, string? error, CancellationToken ct)
        => await PostAsync<object>("update/complete", new { manifest_version = version, status, from_version = fromVersion, to_version = toVersion, error_message = error }, authorized: true, ct);

    private async Task<T?> PostAsync<T>(string endpoint, object body,
        bool authorized, CancellationToken ct)
    {
        var (result, _) = await PostAsyncWithStatus<T>(endpoint, body, authorized, ct);
        return result;
    }

    private async Task<(T? Result, System.Net.HttpStatusCode Status)> PostAsyncWithStatus<T>(
        string endpoint, object body, bool authorized, CancellationToken ct)
    {
        try
        {
            var http = GetOrCreateClient();
            var url = $"{_config.ServerUrl.TrimEnd('/')}/api/v1/collector/{endpoint}";

            var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (authorized)
            {
                string? key = _secure.Get("api_key");
                if (string.IsNullOrEmpty(key))
                    throw new InvalidOperationException("No API key — collector not enrolled.");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }

            string json = JsonSerializer.Serialize(body, _jsonOpts);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            var response = await http.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
            {
                string respBody = await response.Content.ReadAsStringAsync(ct);
                LastRetryAfter = response.Headers.RetryAfter?.Delta;
                _log.LogWarning("POST {Endpoint} → HTTP {Status}: {Body}",
                    endpoint, (int)response.StatusCode,
                    respBody.Length > 200 ? respBody[..200] : respBody);
                return (default, response.StatusCode);
            }

            string respJson = await response.Content.ReadAsStringAsync(ct);
            return (JsonSerializer.Deserialize<T>(respJson, _jsonOpts), response.StatusCode);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "POST {Endpoint} failed", endpoint);
            return (default, System.Net.HttpStatusCode.ServiceUnavailable);
        }
    }

    private HttpClient GetOrCreateClient()
    {
        if (_http != null) return _http;

        if (_config.DisableCrlCheck)
            _log.LogWarning(
                "DisableCrlCheck=true: online CRL fetch is skipped for this collector. " +
                "Certificate chain validation still enforces trust. " +
                "Only use this in private networks without a CRL distribution point.");

        var handler = new HttpClientHandler
        {
            // SSL validation is ALWAYS on.  Custom CA is additive, never a bypass.
            ServerCertificateCustomValidationCallback =
                string.IsNullOrEmpty(_config.CustomCaCertPath)
                    ? null
                    : BuildCustomCaValidator(_config.CustomCaCertPath),

            // CRL check can be disabled for private networks without a published CRL endpoint.
            // Certificate chain validation still runs in both cases.
            CheckCertificateRevocationList = !_config.DisableCrlCheck,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        _http.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Add("X-Collector-Version", "0.1.0");

        return _http;
    }

    internal static Func<HttpRequestMessage, X509Certificate2?, X509Chain?, SslPolicyErrors, bool>
        BuildCustomCaValidator(string caCertPath) => BuildCustomCaValidator(new X509Certificate2(caCertPath));

    internal static Func<HttpRequestMessage, X509Certificate2?, X509Chain?, SslPolicyErrors, bool>
        BuildCustomCaValidator(X509Certificate2 caCert)
    {
        return (_, cert, chain, errors) =>
        {
            if (cert == null || chain == null) return false;
            // The custom CA only replaces "who is trusted" (chain). It never waives "is this the server I asked for": a certificate for another name is refused.
            if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) return false;
            if ((errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return false;

            // The configured CA is the ONLY trust anchor (CustomRootTrust): nothing is added to the Windows certificate store, and - unlike the former
            // "allow unknown CA" flag - the chain counts as trusted, so the revocation list is really evaluated (an untrusted chain reports "revocation unknown").
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Clear();
            chain.ChainPolicy.CustomTrustStore.Add(caCert);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
            chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
            chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(10);

            bool valid = chain.Build(cert);
            if (!valid) return false;

            var root = chain.ChainElements[^1].Certificate;
            return root.Thumbprint.Equals(caCert.Thumbprint, StringComparison.OrdinalIgnoreCase);
        };
    }

    private static List<object> BuildIdentifiers(DeviceIdentity.IdentityPayload id)
    {
        var list = new List<object>();
        if (id.BiosUuid != null) list.Add(new { type = "bios_uuid", value = id.BiosUuid });
        if (id.SerialNumber != null) list.Add(new { type = "serial", value = id.SerialNumber });
        if (id.WmiIdentifyingNumber != null) list.Add(new { type = "wmi_id", value = id.WmiIdentifyingNumber });
        foreach (var mac in id.MacAddresses) list.Add(new { type = "mac", value = mac });
        list.Add(new { type = "hostname", value = id.Hostname });
        // fqdn is not in device_identifiers.type ENUM — sent in system module data instead
        return list;
    }

    public void Dispose() => _http?.Dispose();

    // ── Response DTOs ─────────────────────────────────────────────────────────

    public sealed class EnrollResponse
    {
        [JsonPropertyName("api_key")] public string? ApiKey { get; set; }
        [JsonPropertyName("collector_id")] public int CollectorId { get; set; }
        [JsonPropertyName("sync_interval")] public int SyncInterval { get; set; }
        [JsonPropertyName("modules_enabled")] public List<string> ModulesEnabled { get; set; } = new();
        /// <summary>Per-module collection intervals chosen in the panel (seconds). null = the server says nothing (older server): keep what is configured; {} = no overrides.</summary>
        [JsonPropertyName("module_intervals")] public Dictionary<string, int>? ModuleIntervals { get; set; }
    }

    public sealed class RolloutResponse
    {
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("poll_token")] public string? PollToken { get; set; }
        [JsonPropertyName("retry_after")] public int? RetryAfter { get; set; }
        [JsonPropertyName("enroll_token")] public string? EnrollToken { get; set; }
    }

    /// <summary>Heartbeat status returned by <see cref="CheckinAsync"/>.</summary>
    public enum HeartbeatStatus
    {
        Ok,

        /// <summary>Network error, server error, or transient 401. Preserve credentials, retry with backoff.</summary>
        TransientFailure,

        /// <summary>Server explicitly revoked this key (HTTP 410, or 401 + <c>re_enroll_required:true</c>).</summary>
        ExplicitRevocation,

        /// <summary>HTTP 429: the server is reachable but is rate limiting this address. Not an outage: do not count a missed heartbeat, do not go offline.</summary>
        ServerBusy,
    }

    public sealed class CheckinResponse
    {
        [JsonPropertyName("sync_interval")] public int SyncInterval { get; set; }
        [JsonPropertyName("modules_enabled")] public List<string> ModulesEnabled { get; set; } = new();
        /// <summary>Per-module collection intervals chosen in the panel (seconds). null = the server says nothing (older server): keep what is configured; {} = no overrides.</summary>
        [JsonPropertyName("module_intervals")] public Dictionary<string, int>? ModuleIntervals { get; set; }
        [JsonPropertyName("config_updated")] public bool ConfigUpdated { get; set; }
        // Update availability — set by server when a newer agent version is available for this collector's channel
        [JsonPropertyName("update_available")] public bool UpdateAvailable { get; set; }
        /// <summary>DLP policy of this customer (absent = no policy: keep the local settings, OFF by default).</summary>
        [JsonPropertyName("dlp")] public LiderCollector.Dlp.DlpPolicyDto? Dlp { get; set; }
        /// <summary>Fingerprint of the policy the server sent; echoed back in the heartbeat so the panel can show "applied" vs "pending".</summary>
        [JsonPropertyName("dlp_hash")] public string? DlpHash { get; set; }
        [JsonPropertyName("manifest_version")] public string? ManifestVersion { get; set; }
        // Revocation signal — set when the server has explicitly revoked this API key
        [JsonPropertyName("re_enroll_required")] public bool ReEnrollRequired { get; set; }
    }

    public sealed class ApiResult
    {
        [JsonPropertyName("success")] public bool Success { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
        /// <summary>Delta-sync acknowledgement (servers with delta support only).</summary>
        [JsonPropertyName("sync")] public DeltaSync.SyncResponse? Sync { get; set; }
    }
}
