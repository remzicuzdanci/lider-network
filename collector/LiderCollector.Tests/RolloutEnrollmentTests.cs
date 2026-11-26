using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LiderCollector.Core;
using LiderCollector.Enrollment;
using LiderCollector.Update;
using Microsoft.Extensions.Logging;

namespace LiderCollector.Tests;

/// <summary>
/// Rolled-out enrolment inside the service (rollout.json): real ApiClient, real TLS (pinned root, name constraint, revocation list), real DPAPI store.
/// The fake server answers exactly like RolloutEnrollmentService (202 pending, 200 approved, 403, 410, 429).
/// </summary>
public class RolloutEnrollmentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lc-rollout-" + Guid.NewGuid().ToString("N"));
    private readonly TestPki _pki;
    private readonly Server _server;
    private readonly Log _log = new();
    private DateTime _clock = new(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
    private readonly List<TimeSpan> _waits = new();
    private int _stopAfterWaits = 400;
    private CancellationTokenSource _cts = new();

    private static readonly string Key = "lrk_" + new string('a', 40);
    private static readonly string Poll = new('b', 48);
    private static readonly string Token = "ldt_" + new string('c', 64);

    public RolloutEnrollmentTests()
    {
        Directory.CreateDirectory(_dir);
        _pki = new TestPki(Path.Combine(_dir, "pki"), tlsServer: true, permittedDns: "localhost");
        _server = new Server(_pki.Server!);
    }

    public void Dispose()
    {
        _server.Dispose(); _pki.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private static SecurityIdentifier Me => WindowsIdentity.GetCurrent().User!;
    private string DataPath { get { var p = Path.Combine(_dir, "data"); Directory.CreateDirectory(p); return p; } }
    private SecureStorage Secure() => new(Path.Combine(DataPath, "secure.dat"));
    private string RolloutFile => Path.Combine(DataPath, "rollout.json");

    private CollectorConfig Config()
    {
        var c = CollectorConfig.Load(Path.Combine(DataPath, "collector.json"));
        c.DataPath = DataPath;
        return c;
    }

    private void WriteRequest(string? url = null, string? key = null, int maxAge = 3, bool owned = true)
    {
        File.WriteAllText(RolloutFile, JsonSerializer.Serialize(new
        {
            server_url = url ?? $"https://127.0.0.1:{_server.Port}", rollout_key = key ?? Key, hostname = "pc1.uci.local", machine_sid = "S-1-5-21-1-2-3-1105",
            ad_object_guid = "0f8fad5b-d9cb-469f-a165-70867728950e", domain = "UCI.LOCAL", os = "Windows 11", max_age_days = maxAge,
        }));
        if (owned)
        {
            var f = new FileInfo(RolloutFile); var s = f.GetAccessControl(AccessControlSections.Owner); s.SetOwner(Me); f.SetAccessControl(s);
        }
    }

    private async Task<(bool Result, SecureStorage Secure, CollectorConfig Config)> Run(string? root = null, SecurityIdentifier[]? trusted = null)
    {
        var secure = Secure(); var config = Config();
        using var api = new ApiClient(config, secure, _log.For<ApiClient>());
        var rollout = new RolloutEnrollment(config, secure, api, _log.For<RolloutEnrollment>(), _ => root ?? _pki.RootPemPath, () => _clock,
            (wait, ct) => { _waits.Add(wait); _clock += wait; if (_waits.Count >= _stopAfterWaits) _cts.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; },
            trusted ?? new[] { Me });
        bool result;
        try { result = await rollout.RunAsync(_cts.Token); }
        catch (OperationCanceledException) { result = false; }
        return (result, Secure(), config);
    }

    private TimeSpan Waited => TimeSpan.FromTicks(_waits.Sum(w => w.Ticks));
    private void NoSecretInLogs() { foreach (var s in new[] { Key, Poll, Token }) Assert.DoesNotContain(s, _log.Text); }

    [Fact]
    public async Task Claim_wait_for_approval_then_the_single_use_token_is_stored_and_every_secret_is_cleaned_up()
    {
        _server.On("claim", 202, $"{{\"status\":\"pending_approval\",\"poll_token\":\"{Poll}\",\"retry_after\":300}}");
        _server.On("poll", 202, "{\"status\":\"pending_approval\",\"retry_after\":300}");
        _server.On("poll", 200, $"{{\"status\":\"approved\",\"enroll_token\":\"{Token}\",\"expires_in_hours\":24}}");
        WriteRequest();

        var (ok, secure, config) = await Run();

        Assert.True(ok, _log.Text);
        Assert.Equal(Token, secure.Get("enroll_token"));
        Assert.False(secure.Has("rollout"));
        Assert.False(File.Exists(RolloutFile));
        Assert.Equal(new[] { "claim", "poll", "poll" }, _server.Requests.Select(r => r.Path));
        Assert.Equal(TimeSpan.FromMinutes(10), Waited);
        // exactly the fields the server validates
        var claim = JsonDocument.Parse(_server.Requests.First().Body).RootElement;
        Assert.Equal(new[] { "ad_object_guid", "agent_version", "domain", "hostname", "machine_sid", "os", "rollout_key" }, claim.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(Key, claim.GetProperty("rollout_key").GetString());
        Assert.Equal(Poll, JsonDocument.Parse(_server.Requests.Last().Body).RootElement.GetProperty("poll_token").GetString());
        Assert.All(_server.Requests, r => Assert.DoesNotContain("Authorization:", r.Head));
        // the connection is fixed: https, pinned root, revocation checked
        Assert.StartsWith("https://", config.ServerUrl);
        Assert.Equal(_pki.RootPemPath, config.CustomCaCertPath);
        Assert.False(config.AllowHttp); Assert.False(config.DisableCrlCheck);
        NoSecretInLogs();
    }

    [Fact]
    public async Task While_it_waits_the_key_is_only_in_the_encrypted_store_and_a_restart_continues_with_the_poll()
    {
        _server.On("claim", 202, $"{{\"status\":\"pending_approval\",\"poll_token\":\"{Poll}\",\"retry_after\":300}}");
        _server.On("poll", 202, "{\"status\":\"pending_approval\"}");
        _stopAfterWaits = 3;                        // the computer is shut down while it waits
        WriteRequest();
        var (ok, secure, _) = await Run();
        Assert.False(ok);
        Assert.True(secure.Has("rollout"));
        Assert.False(File.Exists(RolloutFile));
        foreach (var f in Directory.GetFiles(DataPath, "*", SearchOption.AllDirectories))
        {
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(f));
            Assert.DoesNotContain(Key, text); Assert.DoesNotContain(Poll, text);
        }

        _server.Requests.Clear(); _waits.Clear(); _stopAfterWaits = 400; _cts = new();
        _server.Clear("poll"); _server.On("poll", 200, $"{{\"status\":\"approved\",\"enroll_token\":\"{Token}\"}}");
        (ok, secure, _) = await Run();
        Assert.True(ok, _log.Text);
        Assert.Equal(new[] { "poll" }, _server.Requests.Select(r => r.Path));       // no second claim
        Assert.Equal(Token, secure.Get("enroll_token"));
        NoSecretInLogs();
    }

    [Fact]
    public async Task A_refused_claim_is_not_repeated_for_12_hours()
    {
        _server.On("claim", 403, "{\"status\":\"denied\"}");
        _server.On("claim", 202, $"{{\"status\":\"pending_approval\",\"poll_token\":\"{Poll}\"}}");
        _server.On("poll", 200, $"{{\"status\":\"approved\",\"enroll_token\":\"{Token}\"}}");
        WriteRequest();
        var (ok, _, _) = await Run();
        Assert.True(ok, _log.Text);
        Assert.Equal(new[] { "claim", "claim", "poll" }, _server.Requests.Select(r => r.Path));
        Assert.True(Waited >= RolloutEnrollment.HaltAfterRefusal);
        NoSecretInLogs();
    }

    [Theory]
    [InlineData(403)]
    [InlineData(410)]
    public async Task A_rejected_or_already_delivered_poll_halts_and_claims_again(int status)
    {
        _server.On("claim", 202, $"{{\"status\":\"pending_approval\",\"poll_token\":\"{Poll}\"}}");
        _server.On("poll", status, "{\"status\":\"denied\"}");
        _server.On("poll", 200, $"{{\"status\":\"approved\",\"enroll_token\":\"{Token}\"}}");
        WriteRequest();
        var (ok, _, _) = await Run();
        Assert.True(ok, _log.Text);
        Assert.Equal(new[] { "claim", "poll", "claim", "poll" }, _server.Requests.Select(r => r.Path));
        Assert.True(Waited >= RolloutEnrollment.HaltAfterRefusal);
    }

    [Fact]
    public async Task Server_errors_and_rate_limits_are_retried_with_a_growing_delay()
    {
        _server.On("claim", 500, "{}");
        _server.On("claim", 429, "{}", "Retry-After: 120");
        _server.On("claim", 500, "{}");
        _server.On("claim", 202, $"{{\"status\":\"pending_approval\",\"poll_token\":\"{Poll}\",\"retry_after\":60}}");
        _server.On("poll", 200, $"{{\"status\":\"approved\",\"enroll_token\":\"{Token}\"}}");
        WriteRequest();
        var (ok, _, _) = await Run();
        Assert.True(ok, _log.Text);
        Assert.Equal(5, _server.Requests.Count);
        Assert.Equal(TimeSpan.FromMinutes(5 + 2 + 20 + 1), Waited);      // 5 (1st error) + Retry-After + 20 (3rd attempt) + the server's retry_after
    }

    [Fact]
    public async Task Without_an_approval_it_gives_up_after_the_maximum_age_and_forgets_the_key()
    {
        _server.On("claim", 202, $"{{\"status\":\"pending_approval\",\"poll_token\":\"{Poll}\",\"retry_after\":3600}}");
        _server.On("poll", 202, "{\"status\":\"pending_approval\",\"retry_after\":3600}");
        WriteRequest(maxAge: 99);                   // clamped to the longest life of a rollout key
        _stopAfterWaits = 5000;                     // 7 days are waited in steps of at most 5 minutes
        var (ok, secure, _) = await Run();
        Assert.False(ok);
        Assert.False(secure.Has("rollout")); Assert.False(secure.Has("enroll_token"));
        Assert.InRange(Waited, TimeSpan.FromDays(7), TimeSpan.FromDays(7) + TimeSpan.FromHours(2));
        Assert.Contains("giving up", _log.Text);
    }

    [Theory]
    [InlineData("foreign root")]
    [InlineData("revoked certificate")]
    [InlineData("another server name")]
    public async Task Nothing_is_sent_when_the_server_certificate_is_not_acceptable(string problem)
    {
        using var other = new TestPki(Path.Combine(_dir, "other"), problem == "revoked certificate" ? TestPki.Crl.Revoked : TestPki.Crl.Valid, tlsServer: true);
        using var server = new Server(problem == "revoked certificate" ? other.Server! : _pki.Server!);
        server.On("claim", 202, $"{{\"poll_token\":\"{Poll}\"}}");
        WriteRequest($"https://{(problem == "another server name" ? "127.0.0.2" : "127.0.0.1")}:{server.Port}");
        _stopAfterWaits = 2;
        var (ok, secure, _) = await Run(problem == "foreign root" ? other.RootPemPath : problem == "revoked certificate" ? other.RootPemPath : _pki.RootPemPath);
        Assert.False(ok);
        Assert.Empty(server.Requests);              // the handshake is abandoned: the key never leaves
        Assert.True(secure.Has("rollout"));         // retried later
        NoSecretInLogs();
    }

    [Fact]
    public async Task Settings_left_in_the_folder_cannot_weaken_the_connection()
    {
        var planted = Config();
        planted.ServerUrl = "http://10.0.0.66"; planted.AllowHttp = true; planted.DisableCrlCheck = true; planted.CustomCaCertPath = @"C:\Users\Public\evil.pem"; planted.CollectorId = 7;
        planted.Save();
        _server.On("claim", 202, $"{{\"poll_token\":\"{Poll}\"}}");
        _server.On("poll", 200, $"{{\"status\":\"approved\",\"enroll_token\":\"{Token}\"}}");
        WriteRequest();
        var (ok, _, config) = await Run();
        Assert.True(ok, _log.Text);
        var saved = Config();
        Assert.Equal($"https://127.0.0.1:{_server.Port}", saved.ServerUrl);
        Assert.False(saved.AllowHttp); Assert.False(saved.DisableCrlCheck); Assert.Equal(_pki.RootPemPath, saved.CustomCaCertPath); Assert.Equal(0, saved.CollectorId);
    }

    [Theory]
    [InlineData("http://127.0.0.1:1", null)]
    [InlineData(null, "lrk_short")]
    [InlineData("not a url", null)]
    public async Task An_unusable_request_is_deleted_and_nothing_is_sent(string? url, string? key)
    {
        WriteRequest(url, key);
        var (ok, secure, _) = await Run();
        Assert.False(ok);
        Assert.Empty(_server.Requests);
        Assert.False(File.Exists(RolloutFile)); Assert.False(secure.Has("rollout"));
    }

    [Fact]
    public async Task A_request_that_another_account_owns_is_set_aside_and_never_used()
    {
        WriteRequest();
        var (ok, secure, _) = await Run(trusted: new[] { DataDirectorySecurity.LocalSystem });     // the file's owner (the current user) is not trusted
        Assert.False(ok);
        Assert.Empty(_server.Requests);
        Assert.False(File.Exists(RolloutFile)); Assert.False(secure.Has("rollout"));
        Assert.Single(Directory.GetFiles(DataPath, "rollout.json.quarantined-*"));
    }

    [Fact]
    public async Task An_enrolled_computer_keeps_its_identity_and_sends_nothing()
    {
        var c = Config(); c.CollectorId = 14; c.ServerUrl = "https://liderone.uci.local"; c.Save();
        Secure().Set("api_key", "existing-key");
        WriteRequest();
        var (ok, secure, _) = await Run();
        Assert.False(ok);
        Assert.Empty(_server.Requests);
        Assert.Equal("existing-key", secure.Get("api_key")); Assert.Equal(14, Config().CollectorId); Assert.Equal("https://liderone.uci.local", Config().ServerUrl);
        Assert.False(File.Exists(RolloutFile)); Assert.False(secure.Has("rollout"));
    }

    [Fact]
    public async Task Without_a_request_nothing_happens()
    {
        var (ok, _, _) = await Run();
        Assert.False(ok); Assert.Empty(_server.Requests); Assert.Empty(_waits);
    }

    [Fact]
    public void The_built_in_trust_anchor_is_the_pinned_LIDER_root()
    {
        string path = RolloutEnrollment.WritePinnedRoot(DataPath);
        using var cert = new X509Certificate2(path);
        Assert.Equal(UpdatePolicy.RootSha256, Convert.ToHexString(SHA256.HashData(cert.RawData)));
        Assert.Contains("LIDER IT ONE Internal Root CA", cert.Subject);
    }

    [Fact]
    public async Task The_request_written_by_the_installation_script_is_understood_by_the_service()
    {
        string? script = null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && script == null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "envanter", "scripts", "gpo", "Install-LiderCollector.ps1");
            if (File.Exists(candidate)) script = candidate;
        }
        Assert.NotNull(script);
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var body = $@"$ErrorActionPreference = 'Stop'
. {Q(script!)} -ServerUrl 'https://x' -KeyFile 'k' -MsiPath 'm' -MsiSha256 ('0' * 64) -SignerThumbprint ('A' * 40) -StateDir {Q(Path.Combine(_dir, "state"))}
$script:SkipAcl = $true
Write-RolloutRequest {Q(DataPath)} 'https://127.0.0.1:{_server.Port}' '{Key}' @{{ hostname = 'pc7.uci.local'; sid = 'S-1-5-21-9-8-7-1106'; guid = '0f8fad5b-d9cb-469f-a165-70867728950e'; domain = 'UCI.LOCAL'; os = 'Windows 11 Pro ışığı' }} 2 | Out-Null
";
        var ps = Path.Combine(_dir, "write.ps1"); File.WriteAllText(ps, body, new UTF8Encoding(true));
        var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{ps}\"") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        psi.Environment.Remove("PSModulePath");
        using (var p = System.Diagnostics.Process.Start(psi)!) { var err = p.StandardError.ReadToEnd(); p.StandardOutput.ReadToEnd(); p.WaitForExit(); Assert.True(p.ExitCode == 0, err); }

        _server.On("claim", 202, $"{{\"poll_token\":\"{Poll}\"}}");
        _server.On("poll", 200, $"{{\"status\":\"approved\",\"enroll_token\":\"{Token}\"}}");
        var (ok, secure, _) = await Run();

        Assert.True(ok, _log.Text);
        Assert.Equal(Token, secure.Get("enroll_token"));
        var claim = JsonDocument.Parse(_server.Requests.First().Body).RootElement;
        Assert.Equal("pc7.uci.local", claim.GetProperty("hostname").GetString());
        Assert.Equal("S-1-5-21-9-8-7-1106", claim.GetProperty("machine_sid").GetString());
        Assert.Equal("Windows 11 Pro ışığı", claim.GetProperty("os").GetString());
    }

    private sealed class Log
    {
        private readonly StringBuilder _text = new();
        public string Text { get { lock (_text) return _text.ToString(); } }
        public ILogger<T> For<T>() => new Typed<T>(this);
        private sealed class Typed<T>(Log owner) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            { lock (owner._text) owner._text.AppendLine($"[{logLevel}] {formatter(state, exception)} {exception}"); }
        }
    }

    private sealed record Request(string Path, string Head, string Body);

    /// <summary>TLS server with scripted answers per rollout step; the last answer of a step repeats.</summary>
    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<string, Queue<(int, string, string?)>> _script = new();
        public int Port { get; }
        public List<Request> Requests { get; } = new();

        public void On(string step, int status, string body, string? header = null) => _script.GetOrAdd(step, _ => new()).Enqueue((status, body, header));
        public void Clear(string step) => _script.TryRemove(step, out _);

        public Server(X509Certificate2 certificate)
        {
            _listener = TcpListener.Create(0); _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_stop.Token); } catch { break; }
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                using var tls = new SslStream(client.GetStream());
                                await tls.AuthenticateAsServerAsync(certificate);
                                while (true)
                                {
                                    var bytes = new MemoryStream(); var buffer = new byte[4096]; int headerEnd = -1, length = 0;
                                    while (headerEnd < 0 || bytes.Length < headerEnd + 4 + length)
                                    {
                                        int n = await tls.ReadAsync(buffer); if (n == 0) return; bytes.Write(buffer, 0, n);
                                        if (headerEnd < 0 && (headerEnd = Encoding.ASCII.GetString(bytes.ToArray()).IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0)
                                        {
                                            var cl = Encoding.ASCII.GetString(bytes.ToArray(), 0, headerEnd).Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                                            length = cl == null ? 0 : int.Parse(cl.Split(':')[1].Trim());
                                        }
                                    }
                                    var all = Encoding.UTF8.GetString(bytes.ToArray());
                                    var head = all[..all.IndexOf("\r\n\r\n", StringComparison.Ordinal)];
                                    var path = head.Split(' ')[1].Replace("/api/v1/collector/rollout/", "");
                                    lock (Requests) Requests.Add(new Request(path, head, all[(head.Length + 4)..]));
                                    var (status, body, header) = (404, "{}", (string?)null);
                                    if (_script.TryGetValue(path, out var q)) lock (q) (status, body, header) = q.Count > 1 ? q.Dequeue() : q.Peek();
                                    await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n{(header == null ? "" : header + "\r\n")}Connection: close\r\n\r\n{body}"));
                                    await tls.FlushAsync();
                                    return;
                                }
                            }
                            catch { /* a refused handshake is part of the tests */ }
                        }
                    });
                }
            });
        }

        public void Dispose() { _stop.Cancel(); _listener.Stop(); }
    }
}
