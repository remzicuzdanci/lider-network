#Requires -Version 5.1
<#
.SYNOPSIS
    The only code that ever holds a Collector API key in clear text: a small .NET class used by Rotate-CollectorKey.ps1 and by the restore guard of Pilot-Upgrade.ps1.

.DESCRIPTION
    PowerShell passes FILE PATHS in and gets key HASHES (SHA-256, hex) or verdicts out. The key itself never becomes a PowerShell value, so it cannot reach the console, a transcript,
    script-block or module logging, an error record or a report. secure.dat format is the one of the Collector (Core\SecureStorage.cs): JSON dictionary, DPAPI LocalMachine.
    Error messages deliberately carry no content of the file or of the request.
#>
Set-StrictMode -Version Latest

if (-not ('LiderKeyTool' -as [type])) {
    Add-Type -ReferencedAssemblies 'System.dll', 'System.Core.dll', 'System.Security.dll', 'System.Web.Extensions.dll' -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Web.Script.Serialization;

public static class LiderKeyTool
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LiderITONE.Collector.v1");
    private const string KeyName = "api_key";

    private static Dictionary<string, string> Read(string path)
    {
        byte[] encrypted = File.ReadAllBytes(path);
        try
        {
            byte[] plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.LocalMachine);
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(plain));
            if (d == null) throw new InvalidDataException();
            return d;
        }
        catch (Exception) { throw new InvalidDataException("the key store could not be read: " + Path.GetFileName(path)); }
    }

    private static string Sha(string value)
    {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>SHA-256 of the API key inside the store; null when the store holds none.</summary>
    public static string KeyHash(string storePath)
    {
        string key;
        return Read(storePath).TryGetValue(KeyName, out key) && !string.IsNullOrEmpty(key) ? Sha(key) : null;
    }

    /// <summary>Names (never values) of the entries in the store.</summary>
    public static string[] EntryNames(string storePath)
    {
        var d = Read(storePath); var names = new string[d.Count]; d.Keys.CopyTo(names, 0); Array.Sort(names); return names;
    }

    /// <summary>Writes a copy of the store with a NEW random 256-bit API key (every other entry unchanged), reads it back, returns the hash of the new key.</summary>
    public static string CreateRotated(string sourcePath, string newPath)
    {
        var d = Read(sourcePath);
        if (!d.ContainsKey(KeyName)) throw new InvalidDataException("the key store holds no API key");
        var random = new byte[32];
        using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(random);
        string key = BitConverter.ToString(random).Replace("-", "").ToLowerInvariant();
        d[KeyName] = key;
        byte[] plain = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(d));
        byte[] encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.LocalMachine);
        Array.Clear(plain, 0, plain.Length);
        using (var f = new FileStream(newPath, FileMode.Create, FileAccess.Write, FileShare.None)) { f.Write(encrypted, 0, encrypted.Length); f.Flush(true); }
        var back = Read(newPath);
        if (back.Count != d.Count) throw new InvalidDataException("the new key store does not read back");
        foreach (var kv in d) { string v; if (!back.TryGetValue(kv.Key, out v) || v != kv.Value) throw new InvalidDataException("the new key store does not read back"); }
        return Sha(key);
    }

    // ── server certificate: the SAME rule as the Collector (Core\ApiClient.BuildCustomCaValidator) ────────────────
    // The pinned root is the ONLY trust anchor (an exclusive Windows chain engine, what .NET calls CustomRootTrust; .NET Framework has no managed way to ask for it),
    // the revocation list is checked online for everything below the root, and a certificate for another server name is refused. Nothing is added to a Windows store.

    [StructLayout(LayoutKind.Sequential)]
    private struct EngineConfig
    {
        public uint cbSize; public IntPtr hRestrictedRoot, hRestrictedTrust, hRestrictedOther; public uint cAdditionalStore; public IntPtr rghAdditionalStore;
        public uint dwFlags, dwUrlRetrievalTimeout, MaximumCachedCertificates, CycleDetectionModulus; public IntPtr hExclusiveRoot, hExclusiveTrustedPeople;
    }
    [StructLayout(LayoutKind.Sequential)] private struct KeyUsageList { public uint cUsageIdentifier; public IntPtr rgpszUsageIdentifier; }
    [StructLayout(LayoutKind.Sequential)] private struct UsageMatch { public uint dwType; public KeyUsageList Usage; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ChainPara
    {
        public uint cbSize; public UsageMatch RequestedUsage, RequestedIssuancePolicy; public uint dwUrlRetrievalTimeout; public int fCheckRevocationFreshnessTime; public uint dwRevocationFreshnessTime;
    }
    [DllImport("crypt32.dll", SetLastError = true)] private static extern IntPtr CertOpenStore(IntPtr provider, uint encoding, IntPtr cryptProv, uint flags, IntPtr para);
    [DllImport("crypt32.dll")] private static extern bool CertCloseStore(IntPtr store, uint flags);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CertAddCertificateContextToStore(IntPtr store, IntPtr cert, uint disposition, IntPtr storeContext);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CertCreateCertificateChainEngine(ref EngineConfig config, out IntPtr engine);
    [DllImport("crypt32.dll")] private static extern void CertFreeCertificateChainEngine(IntPtr engine);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CertGetCertificateChain(IntPtr engine, IntPtr cert, IntPtr time, IntPtr additionalStore, ref ChainPara para, uint flags, IntPtr reserved, out IntPtr chain);
    [DllImport("crypt32.dll")] private static extern void CertFreeCertificateChain(IntPtr chain);

    private const uint RevocationChainExcludeRoot = 0x40000000, RevocationAccumulativeTimeout = 0x08000000;

    private static IntPtr MemoryStore()
    {
        IntPtr h = CertOpenStore((IntPtr)2, 0, IntPtr.Zero, 0, IntPtr.Zero);
        if (h == IntPtr.Zero) throw new InvalidOperationException("no memory certificate store");
        return h;
    }

    private static void Add(IntPtr store, X509Certificate2 c)
    {
        if (!CertAddCertificateContextToStore(store, c.Handle, 4, IntPtr.Zero)) throw new InvalidOperationException("a certificate could not be added to a memory store");
    }

    /// <summary>null = the chain ends at the pinned root and Windows reports no error at all; otherwise why not.</summary>
    private static string CheckChain(X509Certificate2 root, X509Certificate2 leaf, X509Certificate2[] presented, bool checkRevocation)
    {
        IntPtr roots = IntPtr.Zero, extra = IntPtr.Zero, engine = IntPtr.Zero, context = IntPtr.Zero, oid = IntPtr.Zero, oids = IntPtr.Zero;
        try
        {
            roots = MemoryStore(); Add(roots, root);
            extra = MemoryStore(); Add(extra, root); foreach (var c in presented) Add(extra, c);
            var config = new EngineConfig(); config.cbSize = (uint)Marshal.SizeOf(typeof(EngineConfig)); config.hExclusiveRoot = roots;
            if (!CertCreateCertificateChainEngine(ref config, out engine)) return "the Windows chain engine could not be created (" + Marshal.GetLastWin32Error() + ")";
            oid = Marshal.StringToHGlobalAnsi("1.3.6.1.5.5.7.3.1");
            oids = Marshal.AllocHGlobal(IntPtr.Size); Marshal.WriteIntPtr(oids, oid);
            var para = new ChainPara(); para.cbSize = (uint)Marshal.SizeOf(typeof(ChainPara));
            para.RequestedUsage.Usage.cUsageIdentifier = 1; para.RequestedUsage.Usage.rgpszUsageIdentifier = oids; para.dwUrlRetrievalTimeout = 10000;
            uint flags = checkRevocation ? RevocationChainExcludeRoot | RevocationAccumulativeTimeout : 0;
            if (!CertGetCertificateChain(engine, leaf.Handle, IntPtr.Zero, extra, ref para, flags, IntPtr.Zero, out context)) return "Windows could not build a chain (" + Marshal.GetLastWin32Error() + ")";
            using (var chain = new X509Chain(context))
            {
                var problems = new List<string>();
                foreach (var s in chain.ChainStatus) if (s.Status != X509ChainStatusFlags.NoError && !problems.Contains(s.Status.ToString())) problems.Add(s.Status.ToString());
                int n = chain.ChainElements.Count;
                if (n < 1 || chain.ChainElements[n - 1].Certificate.Thumbprint != root.Thumbprint) problems.Add("the chain does not end at the pinned root");
                return problems.Count == 0 ? null : string.Join(", ", problems.ToArray());
            }
        }
        finally
        {
            if (context != IntPtr.Zero) CertFreeCertificateChain(context);
            if (engine != IntPtr.Zero) CertFreeCertificateChainEngine(engine);
            if (extra != IntPtr.Zero) CertCloseStore(extra, 0);
            if (roots != IntPtr.Zero) CertCloseStore(roots, 0);
            if (oids != IntPtr.Zero) Marshal.FreeHGlobal(oids);
            if (oid != IntPtr.Zero) Marshal.FreeHGlobal(oid);
        }
    }

    private static X509Certificate2[] Presented(X509Chain chain)
    {
        var list = new List<X509Certificate2>();
        if (chain != null) foreach (var e in chain.ChainElements) list.Add(e.Certificate);
        return list.ToArray();
    }

    private static string Describe(X509Certificate2 c) { return "subject '" + c.Subject + "', issuer '" + c.Issuer + "', thumbprint " + c.Thumbprint; }

    /// <summary>null = this server certificate may be trusted with the API key.</summary>
    private static string CheckServer(X509Certificate2 root, X509Certificate certificate, X509Chain presented, SslPolicyErrors errors, bool checkRevocation)
    {
        if (certificate == null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return "the server presented no certificate";
        var leaf = new X509Certificate2(certificate);
        if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) return "the certificate is not for this server name; presented " + Describe(leaf);
        string why = CheckChain(root, leaf, Presented(presented), checkRevocation);
        return why == null ? null : why + "; presented " + Describe(leaf);
    }

    private static X509Certificate2 LoadRoot(string rootPemPath)
    {
        string pem = File.ReadAllText(rootPemPath);
        int a = pem.IndexOf("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal), b = pem.IndexOf("-----END CERTIFICATE-----", StringComparison.Ordinal);
        return a >= 0 && b > a ? new X509Certificate2(Convert.FromBase64String(pem.Substring(a + 27, b - a - 27))) : new X509Certificate2(rootPemPath);
    }

    private static string Extension(X509Certificate2 c, string oid) { var e = c.Extensions[oid]; return e == null ? "(none)" : e.Format(false).Trim(); }

    /// <summary>A TLS handshake ONLY (no request, no key): what the server presents to THIS process and what each check says about it. The handshake is always abandoned.</summary>
    public static string[] Diagnose(string serverUrl, string rootPemPath)
    {
        var lines = new List<string>();
        var url = new Uri(serverUrl);
        X509Certificate2 root = LoadRoot(rootPemPath);
        lines.Add("pinned root: " + Describe(root));
        bool seen = false;
        try
        {
            using (var tcp = new TcpClient())
            {
                tcp.Connect(url.Host, url.Port);
                lines.Add("connected to " + tcp.Client.RemoteEndPoint + " (for " + url.Host + ":" + url.Port + ")");
                using (var tls = new SslStream(tcp.GetStream(), false, delegate(object s, X509Certificate c, X509Chain ch, SslPolicyErrors er)
                {
                    seen = true;
                    lines.Add("Windows default validation says: " + er);
                    if (c == null) return false;
                    var leaf = new X509Certificate2(c);
                    lines.Add("presented certificate: " + Describe(leaf));
                    lines.Add("  valid " + leaf.NotBefore.ToString("yyyy-MM-dd") + " to " + leaf.NotAfter.ToString("yyyy-MM-dd"));
                    lines.Add("  names (SAN): " + Extension(leaf, "2.5.29.17"));
                    lines.Add("  revocation list: " + Extension(leaf, "2.5.29.31"));
                    foreach (var p in Presented(ch)) lines.Add("  in the chain Windows built: " + Describe(p));
                    foreach (bool revocation in new[] { false, true })
                    {
                        string why;
                        try { why = CheckServer(root, c, ch, er, revocation); } catch (Exception ex) { why = ex.GetType().Name + ": " + ex.Message; }
                        lines.Add((revocation ? "pinned root WITH revocation check (the Collector's rule): " : "pinned root, without revocation check: ") + (why == null ? "PASS" : "FAIL - " + why));
                    }
                    return false;
                }))
                    tls.AuthenticateAsClient(url.Host, null, SslProtocols.Tls12, false);
            }
        }
        catch (AuthenticationException) { if (!seen) lines.Add("the TLS handshake failed before a certificate was shown"); }
        catch (Exception ex) { if (!seen) lines.Add("connection failed: " + ex.GetType().Name + ": " + ex.Message); }
        return lines.ToArray();
    }

    /// <summary>
    /// One read-only authenticated request with the key of the given store: "accepted" (200/204), "rejected" (401) or "error: ...".
    /// HTTPS only, the server certificate must pass the Collector's own rule (pinned root only, revocation checked, name matches), no proxy, no redirect.
    /// </summary>
    public static string Probe(string storePath, string serverUrl, string rootPemPath)
    {
        string key;
        if (!Read(storePath).TryGetValue(KeyName, out key) || string.IsNullOrEmpty(key)) return "error: no API key in the store";
        Uri url;
        if (!Uri.TryCreate(serverUrl.TrimEnd('/') + "/api/v1/collector/update/manifest", UriKind.Absolute, out url) || url.Scheme != "https") return "error: the server address is not https";
        X509Certificate2 root;
        try { root = LoadRoot(rootPemPath); }
        catch (Exception) { return "error: the root certificate file could not be read"; }
        if (ServicePointManager.SecurityProtocol != 0) ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;     // 0 = Windows chooses
        string refused = null;
        try
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET"; request.Proxy = null; request.AllowAutoRedirect = false; request.KeepAlive = false; request.Timeout = 20000; request.Accept = "application/json";
            request.ConnectionGroupName = Guid.NewGuid().ToString("N");
            request.ServerCertificateValidationCallback = delegate(object s, X509Certificate c, X509Chain ch, SslPolicyErrors er)
            {
                try { refused = CheckServer(root, c, ch, er, true); } catch (Exception ex) { refused = "the certificate check failed: " + ex.GetType().Name + ": " + ex.Message; }
                return refused == null;       // refused = the handshake is aborted and the key is never sent
            };
            request.Headers["Authorization"] = "Bearer " + key;
            using (var response = (HttpWebResponse)request.GetResponse()) return Verdict((int)response.StatusCode);
        }
        catch (WebException ex)
        {
            var r = ex.Response as HttpWebResponse;
            if (r != null) { using (r) return Verdict((int)r.StatusCode); }
            return "error: " + ex.Status + (refused == null ? "" : " - " + refused);
        }
        catch (Exception ex) { return "error: " + ex.GetType().Name; }
    }

    private static string Verdict(int status)
    {
        if (status == 200 || status == 204) return "accepted";
        if (status == 401) return "rejected";
        return "error: HTTP " + status;
    }
}
'@
}

# ── retired keys (hashes only): a copy of a key store that holds one of these must never be put back ──────────────────
function Get-LcRetiredHashes([string[]]$Files) {
    @($Files | Where-Object { Test-Path -LiteralPath $_ } | ForEach-Object { Get-Content -LiteralPath $_ } | ForEach-Object { "$_".Trim().ToLowerInvariant() } | Where-Object { $_ -match '^[0-9a-f]{64}$' } | Sort-Object -Unique)
}
