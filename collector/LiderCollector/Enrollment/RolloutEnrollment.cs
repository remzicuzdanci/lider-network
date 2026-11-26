using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LiderCollector.Core;
using LiderCollector.Update;
using Microsoft.Extensions.Logging;

namespace LiderCollector.Enrollment;

/// <summary>
/// Enrolment of a centrally rolled-out Collector, done by the SERVICE over its own connection (1.8.1): claim → wait for the administrator's approval → single-use token.
/// The rollout key and the tokens therefore only travel over a connection whose trust anchor is the LIDER root BUILT INTO this signed program (revocation list checked,
/// server name checked) — never through a script's HTTP stack, where TLS inspection software can see them.
///
/// The installation script only leaves <c>rollout.json</c> in the protected data folder. The service accepts it only when SYSTEM or the Administrators group owns it,
/// moves its content into the DPAPI store at once and deletes the file; the pending request survives restarts there and is removed when enrolment is approved or
/// the request is older than its maximum age. Server rules are unchanged: allow-list, computer identity from Active Directory, approval, single-use token.
/// </summary>
public sealed class RolloutEnrollment
{
    public const string FileName = "rollout.json";
    public const string StoreEntry = "rollout";
    public const int MaxAgeDaysLimit = 7;                       // the longest life of a rollout key on the server
    public static readonly TimeSpan HaltAfterRefusal = TimeSpan.FromHours(12);

    private static readonly Regex KeyFormat = new("^lrk_[0-9a-f]{40}$", RegexOptions.CultureInvariant);
    private static readonly Regex PollFormat = new("^[0-9a-f]{48}$", RegexOptions.CultureInvariant);
    private static readonly Regex TokenFormat = new("^ldt_[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    /// <summary>The pending request, as stored (encrypted) between restarts.</summary>
    private sealed class Pending
    {
        [JsonPropertyName("server_url")] public string ServerUrl { get; set; } = "";
        [JsonPropertyName("rollout_key")] public string RolloutKey { get; set; } = "";
        [JsonPropertyName("hostname")] public string Hostname { get; set; } = "";
        [JsonPropertyName("machine_sid")] public string MachineSid { get; set; } = "";
        [JsonPropertyName("ad_object_guid")] public string AdObjectGuid { get; set; } = "";
        [JsonPropertyName("domain")] public string? Domain { get; set; }
        [JsonPropertyName("os")] public string? Os { get; set; }
        [JsonPropertyName("max_age_days")] public int MaxAgeDays { get; set; } = 3;
        [JsonPropertyName("first_seen_utc")] public DateTime FirstSeenUtc { get; set; }
        [JsonPropertyName("poll_token")] public string? PollToken { get; set; }
        [JsonPropertyName("attempts")] public int Attempts { get; set; }
        [JsonPropertyName("next_try_utc")] public DateTime? NextTryUtc { get; set; }
    }

    private readonly CollectorConfig _config;
    private readonly SecureStorage _secure;
    private readonly ApiClient _api;
    private readonly ILogger _log;
    private readonly Func<string, string> _root;
    private readonly Func<DateTime> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly IReadOnlyCollection<SecurityIdentifier> _trustedOwners;

    /// <param name="rootProvider">returns the path of the trust anchor for a data folder (tests); default = the pinned root built into the program</param>
    public RolloutEnrollment(CollectorConfig config, SecureStorage secure, ApiClient api, ILogger log, Func<string, string>? rootProvider = null,
        Func<DateTime>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null, IReadOnlyCollection<SecurityIdentifier>? trustedOwners = null)
    {
        _config = config; _secure = secure; _api = api; _log = log;
        _root = rootProvider ?? WritePinnedRoot;
        _now = now ?? (() => DateTime.UtcNow);
        _delay = delay ?? Task.Delay;
        _trustedOwners = trustedOwners ?? new[] { DataDirectorySecurity.LocalSystem, DataDirectorySecurity.Administrators };
    }

    /// <summary>The LIDER root certificate embedded in the program, written into the data folder; refused unless it is the pinned one.</summary>
    public static string WritePinnedRoot(string dataDir)
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("pki.lider-root-ca.pem")
                             ?? throw new InvalidOperationException("the built-in root certificate is missing");
        using var copy = new MemoryStream(); resource.CopyTo(copy);
        using var cert = new X509Certificate2(copy.ToArray());
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(cert.RawData)), UpdatePolicy.RootSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("the built-in root certificate is not the pinned one");
        string path = Path.Combine(dataDir, "lider-root-ca.pem");
        File.WriteAllBytes(path, copy.ToArray());
        return path;
    }

    /// <summary>
    /// Runs a pending rollout request to its end. true = an enrolment token is now stored (the normal enrolment follows); false = nothing pending, discarded or given up.
    /// Waits (hours if need be) for the administrator's approval; cancellation leaves the request stored for the next start.
    /// </summary>
    public async Task<bool> RunAsync(CancellationToken ct)
    {
        var pending = TakeFile() ?? Stored();
        if (pending == null) return false;
        if (_config.IsEnrolled && _secure.Has("api_key")) { Discard("this computer is already enrolled; the rollout request is discarded and the existing identity kept"); return false; }
        if (_secure.Has("enroll_token")) { Discard("an enrolment token is already stored; the rollout request is no longer needed"); return true; }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = _now();
            if (now - pending.FirstSeenUtc > TimeSpan.FromDays(pending.MaxAgeDays))
            {
                Discard($"Rollout: not approved within {pending.MaxAgeDays} day(s); giving up. An administrator must start a new wave and run the installation again");
                return false;
            }
            if (pending.NextTryUtc is { } next && next > now)
            {
                var wait = next - now;
                await _delay(wait > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : wait, ct);
                continue;
            }

            Connect(pending);
            if (pending.PollToken == null) await ClaimAsync(pending, ct);
            else
            {
                var token = await PollAsync(pending, ct);
                if (token != null)
                {
                    _secure.Set("enroll_token", token);
                    Discard("Rollout: approved; enrolling with the single-use token");
                    return true;
                }
                if (_secure.Get(StoreEntry) == null) return false;
            }
            Keep(pending);
        }
    }

    private async Task ClaimAsync(Pending p, CancellationToken ct)
    {
        var (answer, status, retryAfter) = await _api.RolloutAsync("claim", new
        {
            rollout_key = p.RolloutKey, hostname = p.Hostname, machine_sid = p.MachineSid, ad_object_guid = p.AdObjectGuid,
            domain = p.Domain, agent_version = AppVersion.Current, os = p.Os,
        }, ct);
        int code = (int)status;
        if (code is 200 or 202 && answer?.PollToken is { } poll && PollFormat.IsMatch(poll))
        {
            p.PollToken = poll; p.Attempts = 0; p.NextTryUtc = _now() + RetryAfter(answer.RetryAfter);
            _log.LogInformation("Rollout: claim accepted; waiting for an administrator to approve this computer.");
        }
        else if (code == 403)
        {
            p.NextTryUtc = _now() + HaltAfterRefusal;
            _log.LogError("Rollout: the server refused the claim (not on the allow-list, identity mismatch, or the key is no longer valid). Next attempt in 12 hours.");
        }
        else Later(p, code, retryAfter, "claim");
    }

    private async Task<string?> PollAsync(Pending p, CancellationToken ct)
    {
        var (answer, status, retryAfter) = await _api.RolloutAsync("poll", new { poll_token = p.PollToken }, ct);
        int code = (int)status;
        if (code == 200 && answer?.Status == "approved" && answer.EnrollToken is { } token && TokenFormat.IsMatch(token)) return token;
        if (code == 200 && answer?.Status == "enrolled") { Discard("Rollout: the server says this computer is already enrolled; the request is discarded"); return null; }
        if (code == 202) { p.NextTryUtc = _now() + RetryAfter(answer?.RetryAfter); _log.LogInformation("Rollout: still waiting for approval."); }
        else if (code is 403 or 410)
        {
            p.PollToken = null; p.NextTryUtc = _now() + HaltAfterRefusal;
            _log.LogError("Rollout: the request was rejected or expired, or the token was already delivered (HTTP {Code}). An administrator must reset the computer; next claim in 12 hours.", code);
        }
        else Later(p, code, retryAfter, "poll");
        return null;
    }

    private void Later(Pending p, int code, TimeSpan? retryAfter, string step)
    {
        p.Attempts++;
        var wait = code == 429 ? retryAfter ?? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(Math.Min(60, 5 * Math.Pow(2, Math.Min(p.Attempts - 1, 6))));
        p.NextTryUtc = _now() + wait;
        _log.LogWarning("Rollout: {Step} not possible now (HTTP {Code}); next attempt in {Minutes} minute(s).", step, code, (int)Math.Ceiling(wait.TotalMinutes));
    }

    private static TimeSpan RetryAfter(int? seconds) => TimeSpan.FromSeconds(Math.Clamp(seconds ?? 300, 60, 3600));

    /// <summary>The only connection this request may use: https, the built-in root as the single trust anchor, revocation checked.</summary>
    private void Connect(Pending p)
    {
        _config.ServerUrl = p.ServerUrl;
        _config.CustomCaCertPath = _root(_config.DataPath);
        _config.AllowHttp = false;
        _config.DisableCrlCheck = false;
        _config.CollectorId = 0;
        _config.Save();
    }

    private Pending? TakeFile()
    {
        string path = Path.Combine(_config.DataPath, FileName);
        if (!File.Exists(path)) return null;
        try
        {
            if (new FileInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !_trustedOwners.Contains(owner))
            {
                File.Move(path, path + ".quarantined-" + _now().ToString("yyyyMMddHHmmss"), overwrite: true);
                _log.LogError("Rollout: {File} is not owned by SYSTEM or the Administrators group; it was set aside and not used.", FileName);
                return null;
            }
            var p = JsonSerializer.Deserialize<Pending>(File.ReadAllText(path));
            Erase(path);
            if (p == null || !Uri.TryCreate(p.ServerUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || !KeyFormat.IsMatch(p.RolloutKey ?? "")
                || string.IsNullOrWhiteSpace(p.Hostname) || string.IsNullOrWhiteSpace(p.MachineSid) || string.IsNullOrWhiteSpace(p.AdObjectGuid))
            {
                _log.LogError("Rollout: {File} is incomplete or its server address is not https; it is not used.", FileName);
                return null;
            }
            if (!TestBuild.ServerAllowed(p.ServerUrl)) { _log.LogCritical("TEST-PKI build: the rollout request names a server that is not on the test allow-list; it is not used."); return null; }
            p.FirstSeenUtc = _now(); p.PollToken = null; p.Attempts = 0; p.NextTryUtc = null;
            p.MaxAgeDays = Math.Clamp(p.MaxAgeDays, 1, MaxAgeDaysLimit);
            _secure.Delete("enroll_token");              // a new request replaces whatever an older one left behind
            Keep(p);
            _log.LogInformation("Rollout: request received. ServerUrl={Url}", p.ServerUrl);
            return p;
        }
        catch (JsonException) { Erase(path); _log.LogError("Rollout: {File} is not valid JSON; it is not used.", FileName); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogWarning(ex, "Rollout: could not read {File}.", FileName); return null; }
    }

    private Pending? Stored()
    {
        var json = _secure.Get(StoreEntry);
        if (json == null) return null;
        try { return JsonSerializer.Deserialize<Pending>(json); }
        catch (JsonException) { _secure.Delete(StoreEntry); return null; }
    }

    private void Keep(Pending p) => _secure.Set(StoreEntry, JsonSerializer.Serialize(p));

    private void Discard(string why) { _secure.Delete(StoreEntry); _log.LogInformation("{Why}.", why); }

    private void Erase(string path)
    {
        try { var length = new FileInfo(path).Length; File.WriteAllBytes(path, new byte[length]); } catch { /* deletion below still happens */ }
        try { File.Delete(path); } catch (Exception ex) { _log.LogError(ex, "Rollout: {File} could not be deleted.", FileName); }
    }
}
