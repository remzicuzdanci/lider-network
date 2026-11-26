using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using LiderCollector.Core;

namespace LiderCollector.Tests;

/// <summary>
/// The API key rotation tool (tools\Rotate-CollectorKey.ps1 + CollectorKeyStore.ps1) against the REAL SecureStorage of the Collector and a real TLS listener:
/// the store it writes must be readable by the Collector, it must trust a server certificate exactly when the Collector does (pinned root only, revocation list
/// checked, name matches), never send the key otherwise, and no key may show up in any output.
/// </summary>
public class KeyRotationScriptTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lc-rotcs-" + Guid.NewGuid().ToString("N"));
    private static readonly string Tools = FindTools();

    public KeyRotationScriptTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { DataDirectorySecurity.Harden(_dir, new[] { DataDirectorySecurity.LocalSystem, DataDirectorySecurity.Administrators, System.Security.Principal.WindowsIdentity.GetCurrent().User! }); Directory.Delete(_dir, true); }
        catch { /* temp */ }
    }

    private static string FindTools()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var t = Path.Combine(d.FullName, "tools");
            if (File.Exists(Path.Combine(t, "CollectorKeyStore.ps1"))) return t;
        }
        throw new InvalidOperationException("tools folder not found");
    }

    private static string Q(string s) => "'" + s.Replace("'", "''") + "'";
    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    private static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    private static string Library => $". {Q(Path.Combine(Tools, "CollectorKeyStore.ps1"))}\r\n";
    private static string Probe(string name, string store, string url, string root) => $"\"{name}=$([LiderKeyTool]::Probe({Q(store)}, {Q(url)}, {Q(root)}))\"\r\n";
    private static string Line(string output, string name) => output.Split('\n').Single(l => l.StartsWith(name + "=", StringComparison.Ordinal)).Trim();

    private (int Code, string Output) Ps(string body)
    {
        var file = Path.Combine(Path.GetTempPath(), "lc-rot-" + Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(file, "$ErrorActionPreference = 'Stop'\r\n" + body, new UTF8Encoding(true));
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{file}\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            psi.Environment.Remove("PSModulePath");          // a test host started from PowerShell 7 would hand its modules to Windows PowerShell
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            Assert.True(p.WaitForExit(180000), "powershell did not finish");
            return (p.ExitCode, o.Result + e.Result);
        }
        finally { File.Delete(file); }
    }

    /// <summary>Does the Collector's own HTTP stack (the code of the service) talk to this server?</summary>
    private static async Task<bool> CollectorConnects(string url, X509Certificate2 root)
    {
        using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = ApiClient.BuildCustomCaValidator(root), CheckCertificateRevocationList = true, UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(40) };
        try { using var r = await http.GetAsync(url + "/api/v1/collector/update/manifest"); return true; }
        catch (HttpRequestException) { return false; }
    }

    [Fact]
    public void The_store_written_by_the_tool_is_read_by_the_Collector_with_every_other_entry_unchanged()
    {
        string old = NewKey(), src = Path.Combine(_dir, "secure.dat"), dst = Path.Combine(_dir, "secure.dat.new");
        var store = new SecureStorage(src);
        store.Set("api_key", old);
        store.Set("vmware_password", "Şifre-Ğü \"\\ <>&'");
        var (code, output) = Ps(Library + $"\"old=$([LiderKeyTool]::KeyHash({Q(src)}))\"\r\n\"new=$([LiderKeyTool]::CreateRotated({Q(src)}, {Q(dst)}))\"\r\n\"names=$([LiderKeyTool]::EntryNames({Q(dst)}) -join ',')\"");
        Assert.True(code == 0, output);

        var rotated = new SecureStorage(dst);
        string fresh = rotated.Get("api_key")!;
        Assert.Matches("^[0-9a-f]{64}$", fresh);
        Assert.NotEqual(old, fresh);
        Assert.Equal("Şifre-Ğü \"\\ <>&'", rotated.Get("vmware_password"));
        Assert.Contains("old=" + Sha(old), output);
        Assert.Contains("new=" + Sha(fresh), output);
        Assert.Contains("names=api_key,vmware_password", output);
        Assert.DoesNotContain(old, output);
        Assert.DoesNotContain(fresh, output);
        Assert.Equal(old, new SecureStorage(src).Get("api_key"));       // the source is untouched
    }

    [Fact]
    public void A_damaged_store_gives_an_error_without_any_content()
    {
        string bad = Path.Combine(_dir, "secure.dat");
        File.WriteAllText(bad, "not-a-store-CONTENT-MARKER");
        var (_, output) = Ps(Library + $"try {{ [LiderKeyTool]::KeyHash({Q(bad)}) }} catch {{ \"error: $($_.Exception.Message)\" }}");
        Assert.Contains("the key store could not be read", output);
        Assert.DoesNotContain("CONTENT-MARKER", output);
    }

    [Fact]
    public async Task The_probe_accepts_a_server_like_the_real_one_and_sends_the_key_only_then()
    {
        // like the LIDER PKI: the root permits only a DNS tree by name constraint, the server certificate also names its IP address and has a revocation list
        using var pki = new TestPki(Path.Combine(_dir, "pki"), tlsServer: true, permittedDns: "localhost");
        using var other = new TestPki(Path.Combine(_dir, "other"), tlsServer: true);
        using var server = new FakeServer(pki.Server!);
        string key = NewKey(), store = Path.Combine(_dir, "secure.dat"), wrong = Path.Combine(_dir, "wrong.dat");
        new SecureStorage(store).Set("api_key", key);
        new SecureStorage(wrong).Set("api_key", NewKey());
        server.AcceptedHash = Sha(key);
        string byName = $"https://localhost:{server.Port}", byIp = $"https://127.0.0.1:{server.Port}", otherName = $"https://127.0.0.2:{server.Port}";

        Assert.True(await CollectorConnects(byName, pki.Root), "the Collector itself must accept the test server");
        Assert.True(await CollectorConnects(byIp, pki.Root));
        server.Requests.Clear();
        var (code, output) = Ps(Library + Probe("name", store, byName, pki.RootPemPath) + Probe("ip", store, byIp, pki.RootPemPath) + Probe("wrongkey", wrong, byIp, pki.RootPemPath));
        Assert.True(code == 0, output);
        Assert.Equal("name=accepted", Line(output, "name"));
        Assert.Equal("ip=accepted", Line(output, "ip"));
        Assert.Equal("wrongkey=rejected", Line(output, "wrongkey"));
        Assert.Equal(3, server.Requests.Count);
        Assert.All(server.Requests, r => Assert.StartsWith("GET /api/v1/collector/update/manifest HTTP/1.1", r));

        // nothing may be sent when the certificate is not from the pinned root, names another server, or the address is not https
        Assert.False(await CollectorConnects(byName, other.Root));
        Assert.False(await CollectorConnects(otherName, pki.Root));
        server.Requests.Clear();
        (code, output) = Ps(Library + Probe("foreign", store, byName, other.RootPemPath) + Probe("mismatch", store, otherName, pki.RootPemPath)
            + Probe("http", store, $"http://localhost:{server.Port}", pki.RootPemPath) + Probe("closed", store, "https://localhost:1", pki.RootPemPath));
        Assert.True(code == 0, output);
        foreach (var n in new[] { "foreign", "mismatch", "http", "closed" }) Assert.StartsWith(n + "=error:", Line(output, n));
        Assert.Contains("does not end at the pinned root", Line(output, "foreign"));         // the reason is told, with the presented certificate
        Assert.Contains(pki.Server!.Thumbprint, Line(output, "foreign"));
        Assert.Contains("not for this server name", Line(output, "mismatch"));
        Assert.Empty(server.Requests);

        server.Status = 302;
        (_, output) = Ps(Library + Probe("redirect", store, byName, pki.RootPemPath));
        Assert.Equal("redirect=error: HTTP 302", Line(output, "redirect"));
        Assert.Single(server.Requests);                                   // not followed
        server.Status = 500;
        (_, output) = Ps(Library + Probe("broken", store, byName, pki.RootPemPath));
        Assert.Equal("broken=error: HTTP 500", Line(output, "broken"));
        Assert.DoesNotContain(key, output);
    }

    [Theory]
    [InlineData(nameof(TestPki.Crl.Revoked), "Revoked")]
    [InlineData(nameof(TestPki.Crl.Unreachable), "RevocationStatusUnknown")]
    [InlineData(nameof(TestPki.Crl.Expired), "RevocationStatusUnknown")]
    public async Task A_revocation_problem_stops_the_probe_exactly_as_it_stops_the_Collector(string mode, string reason)
    {
        using var pki = new TestPki(Path.Combine(_dir, "pki"), Enum.Parse<TestPki.Crl>(mode), tlsServer: true);
        using var server = new FakeServer(pki.Server!);
        string key = NewKey(), store = Path.Combine(_dir, "secure.dat");
        new SecureStorage(store).Set("api_key", key);
        server.AcceptedHash = Sha(key);
        string url = $"https://localhost:{server.Port}";

        bool collector = await CollectorConnects(url, pki.Root);
        server.Requests.Clear();
        var (code, output) = Ps(Library + Probe("p", store, url, pki.RootPemPath));
        Assert.True(code == 0, output);
        Assert.False(collector);
        Assert.StartsWith("p=error:", Line(output, "p"));
        Assert.Contains(reason, Line(output, "p"));
        Assert.Empty(server.Requests);
        Assert.DoesNotContain(key, output);
    }

    [Fact]
    public void Diagnose_only_shakes_hands_and_names_the_reason()
    {
        using var pki = new TestPki(Path.Combine(_dir, "pki"), tlsServer: true);
        using var other = new TestPki(Path.Combine(_dir, "other"), tlsServer: true);
        using var server = new FakeServer(pki.Server!);
        string url = $"https://localhost:{server.Port}";
        var (code, output) = Ps(Library + $"[LiderKeyTool]::Diagnose({Q(url)}, {Q(pki.RootPemPath)})\r\n'-----'\r\n[LiderKeyTool]::Diagnose({Q(url)}, {Q(other.RootPemPath)})\r\n'-----'\r\n[LiderKeyTool]::Diagnose('https://localhost:1', {Q(pki.RootPemPath)})");
        Assert.True(code == 0, output);
        var parts = output.Split("-----");
        Assert.Contains("presented certificate: subject 'CN=TEST LIDER Code Signing', issuer 'CN=TEST ROOT", parts[0]);
        Assert.Contains("pinned root, without revocation check: PASS", parts[0]);
        Assert.Contains("pinned root WITH revocation check (the Collector's rule): PASS", parts[0]);
        Assert.Contains("pinned root WITH revocation check (the Collector's rule): FAIL", parts[1]);
        Assert.Contains("does not end at the pinned root", parts[1]);
        Assert.Contains("connection failed", parts[2]);
        Assert.Empty(server.Requests);                                    // not a single byte of a request
    }

    [Fact]
    public void A_whole_rotation_against_a_server_that_only_knows_hashes()
    {
        using var pki = new TestPki(Path.Combine(_dir, "pki"), tlsServer: true, permittedDns: "localhost");
        using var server = new FakeServer(pki.Server!);
        string data = Path.Combine(_dir, "LiderCollector"), backup = Path.Combine(_dir, "LiderCollector-pilot-backup"), reports = Path.Combine(_dir, "report");
        Directory.CreateDirectory(Path.Combine(data, "logs")); Directory.CreateDirectory(backup); Directory.CreateDirectory(reports);
        string root = Path.Combine(data, "lider-root-ca.pem"); File.Copy(pki.RootPemPath, root);
        string old = NewKey(); new SecureStorage(Path.Combine(data, "secure.dat")).Set("api_key", old);
        File.WriteAllText(Path.Combine(data, "collector.json"), JsonSerializer.Serialize(new { server_url = $"https://127.0.0.1:{server.Port}", collector_id = 14, custom_ca_cert_path = root }));
        server.AcceptedHash = Sha(old);

        string Harness(string phase) => $@"
. {Q(Path.Combine(Tools, "Rotate-CollectorKey.ps1"))} -LibraryOnly -ReportDir {Q(reports)}
$me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$script:LcTrusted = @('S-1-5-18', 'S-1-5-32-544', $me); $script:LcOwner = ''
$script:Data = {Q(data)}; $script:BackupRoot = {Q(backup)}
$script:rotRootPin = '{pki.RootSha256}'; $script:rotWait = 0
function Get-SvcStatus {{ if (Test-Path {Q(Path.Combine(_dir, "stopped"))}) {{ 'Stopped' }} else {{ 'Running' }} }}
function Stop-CollectorService($t) {{ Set-Content {Q(Path.Combine(_dir, "stopped"))} x; $true }}
function Start-CollectorService($t) {{ Remove-Item {Q(Path.Combine(_dir, "stopped"))} -ErrorAction SilentlyContinue; $true }}
function Get-InstalledVersionOrNull {{ [version]'1.8.0' }}
function Get-HostName {{ 'ITMANAGAMENT' }}
function Get-AcceptedInventorySince($d, $s) {{ [pscustomobject]@{{ InventorySent = $true; Problems = 0 }} }}
function Start-Sleep {{ }}
foreach ($p in $script:Data, $script:BackupRoot) {{ Protect-LcFolder $p | Out-Null }}
$r = @(Invoke-Rotation '{phase}'); exit [int]$r[-1]
";
        var all = new StringBuilder();
        (int, string) Run(string phase) { var r = Ps(Harness(phase)); all.AppendLine(r.Output); return r; }

        var (code, output) = Run("Status");
        Assert.True(code == 0 && output.Contains("server answer to the current key: accepted"), output);
        (code, output) = Run("Diagnose");
        Assert.True(code == 0 && output.Contains("the Collector's rule): PASS") && output.Contains("root file: the pinned LIDER root"), output);
        (code, output) = Run("Prepare");
        Assert.True(code == 0, output);
        var request = JsonDocument.Parse(File.ReadAllText(Path.Combine(reports, "rotation-request.json"))).RootElement;
        Assert.Equal(Sha(old), request.GetProperty("expected_current_hash").GetString());

        (code, output) = Run("Commit");                                       // the server has not been changed yet
        Assert.True(code == 2, output);
        Assert.Equal(old, new SecureStorage(Path.Combine(data, "secure.dat")).Get("api_key"));

        server.AcceptedHash = request.GetProperty("new_hash").GetString()!;   // the server step: one hash replaced
        (code, output) = Run("Commit");
        Assert.True(code == 0, output);
        (code, output) = Run("Verify");
        Assert.True(code == 0, output);
        Assert.Contains("[PASS] the server accepts the NEW key : accepted", output);
        Assert.Contains("[PASS] the server rejects the OLD key : rejected", output);

        string fresh = new SecureStorage(Path.Combine(data, "secure.dat")).Get("api_key")!;
        Assert.Equal(server.AcceptedHash, Sha(fresh));
        all.AppendLine(string.Join("\n", Directory.GetFiles(reports).Select(File.ReadAllText)));
        all.AppendLine(File.ReadAllText(Path.Combine(data, "rotation-state.json")));
        all.AppendLine(File.ReadAllText(Path.Combine(data, "retired-api-keys.txt")));
        Assert.DoesNotContain(old, all.ToString());
        Assert.DoesNotContain(fresh, all.ToString());
    }

    /// <summary>Answers like the server: 204 when SHA-256 of the bearer key equals the accepted hash, else 401.</summary>
    private sealed class FakeServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        public int Port { get; }
        public volatile string AcceptedHash = "";
        public volatile int Status;
        public List<string> Requests { get; } = new();

        public FakeServer(X509Certificate2 certificate)
        {
            _listener = TcpListener.Create(0);                // IPv4 and IPv6: "localhost" may resolve to either
            _listener.Start();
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
                                var text = new StringBuilder(); var buffer = new byte[4096];
                                while (!text.ToString().Contains("\r\n\r\n")) { int n = await tls.ReadAsync(buffer); if (n == 0) return; text.Append(Encoding.ASCII.GetString(buffer, 0, n)); }
                                lock (Requests) Requests.Add(text.ToString());
                                var line = text.ToString().Split("\r\n").FirstOrDefault(l => l.StartsWith("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase));
                                bool ok = line != null && Sha(line["Authorization: Bearer ".Length..].Trim()) == AcceptedHash;
                                string reply = Status == 302 ? "302 Found\r\nLocation: /elsewhere" : Status != 0 ? $"{Status} Test" : ok ? "204 No Content" : "401 Unauthorized";
                                await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {reply}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                                await tls.FlushAsync();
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
