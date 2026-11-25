using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LiderCollector.Modules;

/// <summary>
/// Reads installed software from the Windows registry: machine-wide 64-bit and 32-bit installs (HKLM, Wow6432Node) AND per-user installs
/// (HKEY_USERS\&lt;sid&gt;, for every user whose profile is currently loaded). Updates / hotfixes (entries with a parent product) are marked as system components.
/// A source that cannot be read is reported (partial), never silently skipped.
/// Server contract: { "items": [ { "name", "vendor", "version", "install_date", "architecture", "source_type", "is_system" } ] }
/// </summary>
public sealed class SoftwareModule : IReportingModule
{
    private readonly ILogger<SoftwareModule> _log;
    public string Name => "software";
    public ModuleReport? LastReport { get; private set; }

    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string UninstallPath32 = @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    public SoftwareModule(ILogger<SoftwareModule> log) => _log = log;

    public Task<object?> RunAsync(CancellationToken ct)
    {
        var t = new SourceTracker();
        var items = new List<SoftwareEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // order matters for dedup: the 64-bit view wins over the 32-bit view, machine-wide wins over per-user
        t.Run("HKLM64", () => Read(Registry.LocalMachine, UninstallPath, "registry_x64", "x64", items, seen), required: true, _log);
        t.Run("HKLM32", () => Read(Registry.LocalMachine, UninstallPath32, "registry_x86", "x86", items, seen), required: false, _log);

        int users = 0;
        t.Run("UserHives", () =>
        {
            foreach (string sid in Registry.Users.GetSubKeyNames())
            {
                if (!SoftwareRules.IsUserSid(sid)) continue;
                users++;
                Read(Registry.Users, sid + "\\" + UninstallPath, "registry_user", "x64", items, seen, quiet: true);
                Read(Registry.Users, sid + "\\" + UninstallPath32, "registry_user", "x86", items, seen, quiet: true);
            }
        }, required: false, _log);
        t.Note("LoadedUserProfiles", users.ToString());   // profiles that are not loaded cannot be read without loading their hive, which this module never does

        items.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        LastReport = t.Finish();
        return Task.FromResult<object?>(new SoftwarePayload { Items = items });
    }

    private static void Read(RegistryKey root, string path, string sourceType, string arch, List<SoftwareEntry> items, HashSet<string> seen, bool quiet = false)
    {
        using var key = root.OpenSubKey(path);
        if (key == null) return;
        foreach (string sub in key.GetSubKeyNames())
        {
            try
            {
                using var appKey = key.OpenSubKey(sub);
                if (appKey == null) continue;
                string? name = appKey.GetValue("DisplayName")?.ToString();
                if (string.IsNullOrWhiteSpace(name)) continue;
                string? version = appKey.GetValue("DisplayVersion")?.ToString();
                string? vendor = appKey.GetValue("Publisher")?.ToString();
                bool isSystem = SoftwareRules.IsSystemComponent(Convert.ToInt32(appKey.GetValue("SystemComponent") ?? 0), appKey.GetValue("ParentKeyName")?.ToString(), appKey.GetValue("ReleaseType")?.ToString());
                if (!seen.Add(SoftwareRules.DedupeKey(name, version, vendor))) continue;
                items.Add(new SoftwareEntry
                {
                    Name = name, Version = version, Vendor = vendor, InstallDate = ParseInstallDate(appKey.GetValue("InstallDate")?.ToString()),
                    Architecture = arch, SourceType = sourceType, IsSystem = isSystem,
                });
            }
            catch when (quiet) { /* one unreadable per-user entry never hides the rest */ }
        }
    }

    private static string? ParseInstallDate(string? raw)
    {
        // Registry stores as YYYYMMDD
        if (raw?.Length == 8 &&
            DateTime.TryParseExact(raw, "yyyyMMdd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var dt))
            return dt.ToString("yyyy-MM-dd");
        return raw;
    }

    public sealed class SoftwarePayload
    {
        [JsonPropertyName("items")] public List<SoftwareEntry> Items { get; set; } = new();
    }

    public sealed class SoftwareEntry
    {
        [JsonPropertyName("name")]         public string? Name         { get; set; }
        [JsonPropertyName("version")]      public string? Version      { get; set; }
        [JsonPropertyName("vendor")]       public string? Vendor       { get; set; }
        [JsonPropertyName("install_date")] public string? InstallDate  { get; set; }
        [JsonPropertyName("architecture")] public string? Architecture { get; set; }
        [JsonPropertyName("source_type")]  public string? SourceType   { get; set; }
        [JsonPropertyName("is_system")]    public bool    IsSystem      { get; set; }
    }
}

/// <summary>Pure rules of the software inventory (fixtures-tested).</summary>
public static class SoftwareRules
{
    private static readonly Regex UserSid = new(@"^S-1-5-21-\d+-\d+-\d+-\d+$", RegexOptions.Compiled);

    /// <summary>A real user profile SID (domain or local account); well-known service SIDs and the "_Classes" hives are not users.</summary>
    public static bool IsUserSid(string? sid) => sid is not null && UserSid.IsMatch(sid);

    /// <summary>
    /// A system component: flagged SystemComponent=1, or an update / hotfix of another product (it has a ParentKeyName, or a ReleaseType of Update / Hotfix / Security Update / Service Pack).
    /// </summary>
    public static bool IsSystemComponent(int systemComponent, string? parentKeyName, string? releaseType) =>
        systemComponent == 1 || !string.IsNullOrWhiteSpace(parentKeyName) ||
        (releaseType is not null && (releaseType.Contains("Update", StringComparison.OrdinalIgnoreCase) || releaseType.Contains("Hotfix", StringComparison.OrdinalIgnoreCase) || releaseType.Contains("Service Pack", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The identity of one installed product for de-duplication across the machine-wide views and the user hives: name + version + vendor. The same product installed for several users appears once.
    /// </summary>
    public static string DedupeKey(string name, string? version, string? vendor) =>
        $"{name.Trim()}|{version?.Trim()}|{vendor?.Trim()}".ToLowerInvariant();
}
