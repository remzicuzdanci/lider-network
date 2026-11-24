using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiderCollector.Dlp;

/// <summary>The DLP policy the server sends in the heartbeat answer ("dlp" block). Absent block = no policy: the Collector keeps what it has (OFF by default).</summary>
public sealed class DlpPolicyDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("print")] public PrintDto? Print { get; set; }
    [JsonPropertyName("usb")] public UsbDto? Usb { get; set; }
    [JsonPropertyName("files")] public FilesDto? Files { get; set; }
    [JsonPropertyName("app_usage")] public AppUsageDto? AppUsage { get; set; }
    [JsonPropertyName("sensitive")] public SensitiveDto? Sensitive { get; set; }
    [JsonPropertyName("rdp")] public RdpDto? Rdp { get; set; }
    [JsonPropertyName("clipboard")] public ClipboardDto? Clipboard { get; set; }
    [JsonPropertyName("scope")] public ScopeDto? Scope { get; set; }
    public sealed class ClipboardDto { [JsonPropertyName("enabled")] public bool Enabled { get; set; } }
    public sealed class ScopeDto { [JsonPropertyName("only_users")] public List<string>? OnlyUsers { get; set; } }
    public sealed class RdpDto { [JsonPropertyName("enabled")] public bool Enabled { get; set; } [JsonPropertyName("address_mode")] public string? AddressMode { get; set; } }
    public sealed class SensitiveDto { [JsonPropertyName("enabled")] public bool Enabled { get; set; } [JsonPropertyName("paths")] public List<string>? Paths { get; set; } [JsonPropertyName("rules")] public List<string>? Rules { get; set; } [JsonPropertyName("extensions")] public List<string>? Extensions { get; set; } [JsonPropertyName("max_file_mb")] public int? MaxFileMb { get; set; } [JsonPropertyName("custom")] public List<CustomDto>? Custom { get; set; } }
    public sealed class CustomDto { [JsonPropertyName("key")] public string? Key { get; set; } [JsonPropertyName("kind")] public string? Kind { get; set; } [JsonPropertyName("pattern")] public string? Pattern { get; set; } [JsonPropertyName("min")] public int Min { get; set; } }
    public sealed class PrintDto { [JsonPropertyName("enabled")] public bool Enabled { get; set; } [JsonPropertyName("document_name")] public string? DocumentName { get; set; } }
    public sealed class UsbDto { [JsonPropertyName("enabled")] public bool Enabled { get; set; } [JsonPropertyName("file_events")] public bool FileEvents { get; set; } = true; [JsonPropertyName("mode")] public string? Mode { get; set; } }
    public sealed class FilesDto { [JsonPropertyName("enabled")] public bool Enabled { get; set; } [JsonPropertyName("paths")] public List<string>? Paths { get; set; } [JsonPropertyName("path_mode")] public string? PathMode { get; set; } }
    public sealed class AppUsageDto { [JsonPropertyName("enabled")] public bool Enabled { get; set; } [JsonPropertyName("title_mode")] public string? TitleMode { get; set; } }
}

public static class DlpPolicy
{
    private static readonly string[] NameModes = { "full", "extension", "hash", "none" };
    private static readonly string[] PathModes = { "full", "folder", "hash" };
    private static readonly string[] TitleModes = { "none", "hash", "full" };
    public const string FileName = "dlp-policy.json";

    /// <summary>Fingerprint (16 hex) of the last policy this Collector applied, as sent by the server. Reported in the heartbeat; never used to decide anything.</summary>
    public static volatile string? AppliedHash;

    public static string? SanitizeHash(string? h) => h is { Length: 16 } && h.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? h : null;

    /// <summary>Source status entries for the heartbeat: the DLP sources plus "policy" (message = applied fingerprint) when a policy was applied.</summary>
    public static List<object>? WithPolicyStatus(IEnumerable<DlpSourceStatus>? sources)
    {
        var l = (sources ?? Array.Empty<DlpSourceStatus>()).Select(s => (object)new { source = s.Source, state = s.State, message = s.Message, at = s.AtUtc.ToString("O") }).ToList();
        if (AppliedHash is { } h) { l.Add(new { source = "policy", state = "ok", message = h, at = DateTime.UtcNow.ToString("O") }); if (Live is { } cfg) l.Add(new { source = "policy_effective", state = "ok", message = EffectiveSummary(cfg), at = DateTime.UtcNow.ToString("O") }); }
        return l.Count > 0 ? l : null;
    }

    /// <summary>Applies a policy to the running settings. Unknown / invalid values are ignored (never guessed); a source can only be ON when the master switch is ON. Returns true when something changed.</summary>
    public static bool Apply(DlpConfig cfg, DlpPolicyDto? p)
    {
        if (p is null) return false;
        var before = State(cfg);
        cfg.Enabled = p.Enabled;
        cfg.Print.Enabled = p.Enabled && p.Print?.Enabled == true;
        if (p.Print?.DocumentName is { } m && NameModes.Contains(m)) cfg.Print.DocumentName = m;
        cfg.Usb.Enabled = p.Enabled && p.Usb?.Enabled == true;
        if (p.Usb is not null) cfg.Usb.FileEvents = p.Usb.FileEvents;
        cfg.Usb.Mode = "monitor";   // the only mode this Collector implements: a policy asking for anything else is ignored, nothing is ever blocked
        cfg.Files.Enabled = p.Enabled && p.Files?.Enabled == true;
        if (p.Files?.Paths is { } paths) cfg.Files.Paths = paths.Where(x => !string.IsNullOrWhiteSpace(x)).Take(DlpConfig.FilesConfig.MaxRoots).ToList();
        if (p.Files?.PathMode is { } pm && PathModes.Contains(pm)) cfg.Files.PathMode = pm;
        cfg.AppUsage.Enabled = p.Enabled && p.AppUsage?.Enabled == true;
        if (p.AppUsage?.TitleMode is { } tm && TitleModes.Contains(tm)) cfg.AppUsage.TitleMode = tm;
        cfg.Rdp.Enabled = p.Enabled && p.Rdp?.Enabled == true;
        if (p.Rdp?.AddressMode is "full" or "none") cfg.Rdp.AddressMode = p.Rdp.AddressMode!;
        cfg.Clipboard.Enabled = p.Enabled && p.Clipboard?.Enabled == true;
        cfg.OnlyUsers = CleanUsers(p.Scope?.OnlyUsers);   // a policy without a scope applies to everyone: the filter is cleared, never kept from an older policy
        cfg.Sensitive.Enabled = p.Enabled && p.Sensitive?.Enabled == true;
        if (p.Sensitive?.Paths is { } sp) cfg.Sensitive.Paths = sp.Where(x => !string.IsNullOrWhiteSpace(x)).Take(10).ToList();
        if (p.Sensitive?.Rules is { } sr) cfg.Sensitive.Rules = sr.Select(x => x.ToLowerInvariant()).Where(x => SensitiveDetectors.AllRules.Contains(x)).Distinct().ToList();
        if (p.Sensitive?.Extensions is { } se) cfg.Sensitive.Extensions = se.Where(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 8).Take(20).ToList();
        if (p.Sensitive?.Custom is { } cu) cfg.Sensitive.Custom = cu.Where(x => x.Key is { } k && System.Text.RegularExpressions.Regex.IsMatch(k, @"^custom_[0-9]{1,9}$") && x.Kind is "regex" or "keyword" && !string.IsNullOrWhiteSpace(x.Pattern) && x.Pattern!.Length <= 4000)
            .Take(50).Select(x => new DlpConfig.CustomRule(x.Key!, x.Kind!, x.Pattern!, Math.Clamp(x.Min, 1, 1000))).ToList();
        if (p.Sensitive?.MaxFileMb is { } mb) cfg.Sensitive.MaxFileMb = Math.Clamp(mb, 1, 50);
        return before != State(cfg);
    }

    private static string State(DlpConfig c) => string.Join("|", c.Enabled, c.Print.Enabled, c.Print.DocumentName, c.Usb.Enabled, c.Usb.FileEvents, c.Files.Enabled, c.Files.PathMode, string.Join(";", c.Files.Paths), c.AppUsage.Enabled, c.AppUsage.TitleMode, c.Sensitive.Enabled, string.Join(";", c.Sensitive.Paths), string.Join(",", c.Sensitive.Rules), string.Join(",", c.Sensitive.Extensions), c.Sensitive.MaxFileMb, c.Rdp.Enabled, c.Rdp.AddressMode, c.Clipboard.Enabled, string.Join(";", c.OnlyUsers), string.Join(";", c.Sensitive.Custom.Select(x => x.Key + x.Kind + x.Pattern + x.Min)));

    /// <summary>Accounts of a user-group policy: trimmed, lower-cased, no control characters, at most 200.</summary>
    public static List<string> CleanUsers(List<string>? users) => (users ?? new()).Select(u => new string((u ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim().ToLowerInvariant()).Where(u => u.Length is > 0 and <= 190).Distinct().Take(200).ToList();

    /// <summary>What this Collector is REALLY running after the policy was applied, e.g. "files=1,usb=0,...". Reported in the heartbeat so the panel can compare it with what the policy says (verification, not just receipt).</summary>
    public static string EffectiveSummary(DlpConfig c) => string.Join(",", new[]
    {
        "on=" + B(c.Enabled), "print=" + B(c.Enabled && c.Print.Enabled), "usb=" + B(c.Enabled && c.Usb.Enabled), "files=" + B(c.Enabled && c.Files.Enabled), "apps=" + B(c.Enabled && c.AppUsage.Enabled),
        "sensitive=" + B(c.Enabled && c.Sensitive.Enabled), "rdp=" + B(c.Enabled && c.Rdp.Enabled), "clipboard=" + B(c.Enabled && c.Clipboard.Enabled), "users=" + c.OnlyUsers.Count,
    });
    private static string B(bool v) => v ? "1" : "0";

    /// <summary>The configuration whose effective state is reported (set by the worker; null = nothing applied yet).</summary>
    public static volatile DlpConfig? Live;

    public static void Save(string dataPath, DlpPolicyDto p)
    {
        string path = Path.Combine(dataPath, FileName), tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(p)); File.Move(tmp, path, overwrite: true);   // atomic
    }

    public static DlpPolicyDto? Load(string dataPath)
    {
        try { string p = Path.Combine(dataPath, FileName); return File.Exists(p) ? JsonSerializer.Deserialize<DlpPolicyDto>(File.ReadAllText(p)) : null; } catch { return null; }
    }
}
