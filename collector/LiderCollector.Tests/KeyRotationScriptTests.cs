using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using LiderCollector.Core;
using Serilog;
using Serilog.Extensions.Logging;

namespace LiderCollector.Tests;

/// <summary>
/// The API key rotation tool (tools\Rotate-CollectorKey.ps1 + CollectorKeyStore.ps1) against the REAL Collector code: the key store it writes must be readable by the
/// Collector, and what it reads as proof must be what the Collector's own connection (pinned root, revocation list, server name) and offline queue really do and log.
/// The tool itself opens no network connection.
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
    public async Task The_real_connection_code_keeps_identity_and_queue_on_a_refused_key_and_writes_the_records_the_tool_reads()
    {
        // like the LIDER PKI: name-constrained root, server certificate with a revocation list, reached by IP address
        using var pki = new TestPki(Path.Combine(_dir, "pki"), tlsServer: true, permittedDns: "localhost");
        using var server = new FakeServer(pki.Server!);
        string data = Path.Combine(_dir, "data"), logs = Path.Combine(data, "logs"); Directory.CreateDirectory(logs);
        string old = NewKey(), storePath = Path.Combine(data, "secure.dat"), newPath = Path.Combine(data, "secure.dat.new");
        new SecureStorage(storePath).Set("api_key", old);
        var config = CollectorConfig.Load(Path.Combine(data, "collector.json"));
        config.ServerUrl = $"https://127.0.0.1:{server.Port}"; config.CustomCaCertPath = pki.RootPemPath; config.CollectorId = 14; config.Save();
        using var queue = new LocalQueue(Path.Combine(data, "queue.db"));
        queue.Enqueue("inventory", new { hostname = "ITMANAGAMENT", marker = "queued-before-the-rotation" });

        // the server step has happened: the server knows only the hash of the NEW key
        var (code, output) = Ps(Library + $"[LiderKeyTool]::CreateRotated({Q(storePath)}, {Q(newPath)})");
        Assert.True(code == 0, output);
        server.AcceptedHash = output.Trim();

        string mark = Path.Combine(_dir, "mark.json");
        string tool = $". {Q(Path.Combine(Tools, "Rotate-CollectorKey.ps1"))} -LibraryOnly\r\n$script:Data = {Q(data)}\r\n";
        string TakeMark() => tool + $"Get-LogMark | ConvertTo-Json -Depth 6 | Set-Content {Q(mark)}";
        string Judge() => tool + $"$m = Get-Content {Q(mark)} -Raw | ConvertFrom-Json; $l = @(Get-NewLogLines $m)\r\n\"key=$(Get-Verdict $l 'key')\"; \"inventory=$(Get-Verdict $l 'inventory')\"; \"evidence=$(Format-Evidence $l 'HTTP 401')\"";

        async Task<(ApiClient.HeartbeatStatus Heartbeat, FlushStats Flush)> ServiceRun()
        {
            // exactly the file log of the service (Program.cs), written by the real ApiClient
            using var file = new LoggerConfiguration().MinimumLevel.Information()
                .WriteTo.File(Path.Combine(logs, "collector-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}").CreateLogger();
            using var factory = new SerilogLoggerFactory(file);
            var secure = new SecureStorage(storePath);                 // read at start, like the service
            using var api = new ApiClient(config, secure, new Microsoft.Extensions.Logging.Logger<ApiClient>(factory));
            var (_, status) = await api.CheckinAsync(new DeviceIdentity.IdentityPayload { Hostname = "ITMANAGAMENT" });
            var flusher = new QueueFlusher(queue, (item, ct) => api.SendQueuedAsync(item.Endpoint, JsonSerializer.Deserialize<object>(item.PayloadJson)!, ct));
            return (status, await flusher.FlushAsync(default));
        }

        // ── the old key, after the server step ──
        Assert.Equal(0, Ps(TakeMark()).Code);
        var refused = await ServiceRun();
        Assert.Equal(ApiClient.HeartbeatStatus.TransientFailure, refused.Heartbeat);   // NOT a revocation: nothing is wiped
        Assert.Equal(old, new SecureStorage(storePath).Get("api_key"));
        Assert.Equal(1, refused.Flush.Failed);
        Assert.Equal(1, queue.Count());                                                // the queued item is still there
        (_, output) = Ps(Judge());
        Assert.Contains("key=rejected", output);
        Assert.Contains("inventory=rejected", output);
        Assert.Matches("evidence=.*HTTP 401", output);
        Assert.DoesNotContain(old, output);

        // ── the new key ──
        File.Move(newPath, storePath, overwrite: true);
        string fresh = new SecureStorage(storePath).Get("api_key")!;
        server.Requests.Clear();
        Assert.Equal(0, Ps(TakeMark()).Code);
        var accepted = await ServiceRun();
        Assert.Equal(ApiClient.HeartbeatStatus.Ok, accepted.Heartbeat);
        Assert.Equal(1, accepted.Flush.Delivered);
        Assert.Equal(0, queue.Count());
        Assert.Contains(server.Requests, r => r.Contains("queued-before-the-rotation"));
        (_, output) = Ps(Judge());
        Assert.Contains("key=none", output);                      // no refusal; the "accepted" records are written by the worker (checked below)
        Assert.DoesNotContain("rejected", output);

        string everything = string.Join("\n", Directory.GetFiles(logs).Select(f => { using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); return new StreamReader(s).ReadToEnd(); }));
        Assert.Contains("POST checkin → HTTP 401", everything);
        Assert.DoesNotContain(old, everything);
        Assert.DoesNotContain(fresh, everything);
    }

    [Fact]
    public void The_records_written_by_the_worker_are_the_ones_the_tool_looks_for()
    {
        // the worker cannot run here (it uses the machine's real data folder); its fixed log texts are the contract, unchanged since the installed 1.8.0
        var src = Path.Combine(Path.GetDirectoryName(Tools)!, "LiderCollector", "CollectorWorker.cs");
        var worker = File.ReadAllText(src);
        foreach (var text in new[] { "Inventory sync sent (", "Flushed {Count} queued items", "Server has explicitly revoked this agent's API key", "Offline queue limit reached", "No enrollment token", "Enrollment attempt" })
            Assert.Contains(text, worker);
    }

    [Fact]
    public async Task The_server_certificate_rule_stays_with_the_Collector_a_foreign_or_revoked_certificate_gets_no_key()
    {
        using var pki = new TestPki(Path.Combine(_dir, "pki"), tlsServer: true);
        using var other = new TestPki(Path.Combine(_dir, "other"), tlsServer: true);
        using var revoked = new TestPki(Path.Combine(_dir, "revoked"), TestPki.Crl.Revoked, tlsServer: true);
        string storePath = Path.Combine(_dir, "secure.dat");
        new SecureStorage(storePath).Set("api_key", NewKey());

        foreach (var (serverPki, trusted, host) in new[] { (pki, other.RootPemPath, "localhost"), (revoked, revoked.RootPemPath, "localhost"), (pki, pki.RootPemPath, "127.0.0.2") })
        {
            using var server = new FakeServer(serverPki.Server!);
            var config = CollectorConfig.Load(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json"));
            config.ServerUrl = $"https://{host}:{server.Port}"; config.CustomCaCertPath = trusted; config.CollectorId = 14;
            using var api = new ApiClient(config, new SecureStorage(storePath), Microsoft.Extensions.Logging.Abstractions.NullLogger<ApiClient>.Instance);
            var (_, status) = await api.CheckinAsync(new DeviceIdentity.IdentityPayload { Hostname = "x" });
            Assert.Equal(ApiClient.HeartbeatStatus.TransientFailure, status);
            Assert.Empty(server.Requests);                          // the handshake is abandoned: no request, no key
        }
    }

    /// <summary>Answers like the server: 200 when SHA-256 of the bearer key equals the accepted hash, else 401.</summary>
    private sealed class FakeServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        public int Port { get; }
        public volatile string AcceptedHash = "";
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
                                var bytes = new MemoryStream(); var buffer = new byte[4096];
                                int headerEnd = -1, length = 0;
                                while (headerEnd < 0 || bytes.Length < headerEnd + 4 + length)
                                {
                                    int n = await tls.ReadAsync(buffer); if (n == 0) return; bytes.Write(buffer, 0, n);
                                    if (headerEnd < 0 && (headerEnd = Encoding.ASCII.GetString(bytes.ToArray()).IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0)
                                    {
                                        var cl = Encoding.ASCII.GetString(bytes.ToArray(), 0, headerEnd).Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                                        length = cl == null ? 0 : int.Parse(cl.Split(':')[1].Trim());
                                    }
                                }
                                var text = Encoding.UTF8.GetString(bytes.ToArray());
                                lock (Requests) Requests.Add(text);
                                var auth = text.Split("\r\n").FirstOrDefault(l => l.StartsWith("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase));
                                bool ok = auth != null && Sha(auth["Authorization: Bearer ".Length..].Trim()) == AcceptedHash;
                                string body = ok ? "{\"success\":true,\"sync_interval\":900}" : "{\"error\":\"Unauthorized\"}";
                                await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {(ok ? "200 OK" : "401 Unauthorized")}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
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
