#Requires -Version 5.1
<#
.SYNOPSIS
    The only code that ever holds a Collector API key in clear text: a small .NET class used by Rotate-CollectorKey.ps1 and by the restore guard of Pilot-Upgrade.ps1.

.DESCRIPTION
    PowerShell passes FILE PATHS in and gets key HASHES (SHA-256, hex) out; this class opens no network connection. The key itself never becomes a PowerShell value, so it cannot reach the console, a transcript,
    script-block or module logging, an error record or a report. secure.dat format is the one of the Collector (Core\SecureStorage.cs): JSON dictionary, DPAPI LocalMachine.
    Error messages deliberately carry no content of the file or of the request.
#>
Set-StrictMode -Version Latest

if (-not ('LiderKeyTool' -as [type])) {
    Add-Type -ReferencedAssemblies 'System.dll', 'System.Core.dll', 'System.Security.dll', 'System.Web.Extensions.dll' -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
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
}
'@
}

# ── retired keys (hashes only): a copy of a key store that holds one of these must never be put back ──────────────────
function Get-LcRetiredHashes([string[]]$Files) {
    @($Files | Where-Object { Test-Path -LiteralPath $_ } | ForEach-Object { Get-Content -LiteralPath $_ } | ForEach-Object { "$_".Trim().ToLowerInvariant() } | Where-Object { $_ -match '^[0-9a-f]{64}$' } | Sort-Object -Unique)
}
