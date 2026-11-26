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
/// the store it writes must be readable by the Collector, the probe must only send the key over TLS that chains to the pinned root, and no key may show up in any output.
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

    [Fact]
    public void The_store_written_by_the_tool_is_read_by_the_Collector_with_every_other_entry_unchanged()
    {
        string old = NewKey(), src = Path.Combine(_dir, "secure.dat"), dst = Path.Combine(_dir, "secure.dat.new");
        var store = new SecureStorage(src);
        store.Set("api_key", old);
        store.Set("vmware_password", "Şifre-Ğü \"\\ <>&'");
        var (code, output) = Ps($". {Q(Path.Combine(Tools, "CollectorKeyStore.ps1"))}\r\n\"old=$([LiderKeyTool]::KeyHash({Q(src)}))\"\r\n\"new=$([LiderKeyTool]::CreateRotated({Q(src)}, {Q(dst)}))\"\r\n\"names=$([LiderKeyTool]::EntryNames({Q(dst)}) -join ',')\"");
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
        var (_, output) = Ps($". {Q(Path.Combine(Tools, "CollectorKeyStore.ps1"))}\r\ntry {{ [LiderKeyTool]::KeyHash({Q(bad)}) }} catch {{ \"error: $($_.Exception.Message)\" }}");
        Assert.Contains("the key store could not be read", output);
        Assert.DoesNotContain("CONTENT-MARKER", output);
    }

    [Fact]
    public void The_probe_sends_the_key_only_over_tls_that_chains_to_the_pinned_root()
    {
        using var pki = new Pki();
        using var other = new Pki();
        using var server = new FakeServer(pki.Server);
        string key = NewKey(), store = Path.Combine(_dir, "secure.dat"), wrong = Path.Combine(_dir, "wrong.dat");
        new SecureStorage(store).Set("api_key", key);
        new SecureStorage(wrong).Set("api_key", NewKey());
        server.AcceptedHash = Sha(key);
        string root = Path.Combine(_dir, "root.pem"), foreign = Path.Combine(_dir, "foreign.pem");
        File.WriteAllText(root, pki.RootPem); File.WriteAllText(foreign, other.RootPem);
        string lib = $". {Q(Path.Combine(Tools, "CollectorKeyStore.ps1"))}\r\n";
        string Probe(string name, string s, string url, string ca) => $"\"{name}=$([LiderKeyTool]::Probe({Q(s)}, {Q(url)}, {Q(ca)}))\"\r\n";
        string good = $"https://localhost:{server.Port}";

        var (code, output) = Ps(lib + Probe("right", store, good, root) + Probe("wrong", wrong, good, root));
        Assert.True(code == 0, output);
        Assert.Contains("right=accepted", output);
        Assert.Contains("wrong=rejected", output);
        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, r => Assert.StartsWith("GET /api/v1/collector/update/manifest HTTP/1.1", r));

        // nothing may be sent when the certificate is not from the pinned root, the name differs, or the address is not https
        server.Requests.Clear();
        (code, output) = Ps(lib + Probe("foreign", store, good, foreign) + Probe("name", store, $"https://127.0.0.1:{server.Port}", root)
            + Probe("http", store, $"http://localhost:{server.Port}", root) + Probe("closed", store, "https://localhost:1", root));
        Assert.True(code == 0, output);
        foreach (var n in new[] { "foreign", "name", "http", "closed" }) Assert.Contains(n + "=error:", output);
        Assert.Empty(server.Requests);

        server.Status = 302;
        (code, output) = Ps(lib + Probe("redirect", store, good, root));
        Assert.Contains("redirect=error: HTTP 302", output);
        Assert.Single(server.Requests);                                   // not followed
        server.Status = 500;
        (_, output) = Ps(lib + Probe("broken", store, good, root));
        Assert.Contains("broken=error: HTTP 500", output);
        Assert.DoesNotContain(key, output);
    }

    [Fact]
    public void A_whole_rotation_against_a_server_that_only_knows_hashes()
    {
        using var pki = new Pki();
        using var server = new FakeServer(pki.Server);
        string data = Path.Combine(_dir, "LiderCollector"), backup = Path.Combine(_dir, "LiderCollector-pilot-backup"), reports = Path.Combine(_dir, "report");
        Directory.CreateDirectory(Path.Combine(data, "logs")); Directory.CreateDirectory(backup); Directory.CreateDirectory(reports);
        string root = Path.Combine(data, "lider-root-ca.pem"); File.WriteAllText(root, pki.RootPem);
        string old = NewKey(); new SecureStorage(Path.Combine(data, "secure.dat")).Set("api_key", old);
        File.WriteAllText(Path.Combine(data, "collector.json"), JsonSerializer.Serialize(new { server_url = $"https://localhost:{server.Port}", collector_id = 14, custom_ca_cert_path = root }));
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

        var (code, output) = Run("Prepare");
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

    /// <summary>A throw-away root CA and a server certificate for "localhost" only.</summary>
    private sealed class Pki : IDisposable
    {
        public X509Certificate2 Server { get; }
        public string RootPem { get; }
        public string RootSha256 { get; }

        public Pki()
        {
            using var rootKey = RSA.Create(2048);
            var rr = new CertificateRequest($"CN=Test Root {Guid.NewGuid():N}", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            rr.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rr.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            using var root = rr.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
            using var key = RSA.Create(2048);
            var lr = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost");
            lr.CertificateExtensions.Add(san.Build());
            lr.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            using var leaf = lr.Create(root, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(12));
            using var withKey = leaf.CopyWithPrivateKey(key);
            Server = new X509Certificate2(withKey.Export(X509ContentType.Pfx, "t"), "t");
            RootPem = root.ExportCertificatePem();
            RootSha256 = Convert.ToHexString(SHA256.HashData(root.RawData));
        }

        public void Dispose() => Server.Dispose();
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
