using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiderCollector.Core;

/// <summary>
/// Persistent configuration stored in collector.json (non-sensitive parts).
/// Sensitive values (api_key) are stored separately via SecureStorage / DPAPI.
/// </summary>
public sealed class CollectorConfig
{
    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private string _filePath = string.Empty;

    // ── Connection ──────────────────────────────────────────────────────────
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>Path to a custom CA certificate in PEM/CRT format (null = use system trust store).</summary>
    public string? CustomCaCertPath { get; set; }

    /// <summary>
    /// Allow plain HTTP connections to ServerUrl.  Default false (production safe).
    /// Set true only in development environments.  NEVER set in a production deployment.
    /// </summary>
    public bool AllowHttp { get; set; } = false;

    /// <summary>
    /// Set true for private networks where the CA does not publish a CRL endpoint.
    /// Certificate chain validation still runs; only the online CRL fetch is skipped.
    /// </summary>
    public bool DisableCrlCheck { get; set; } = false;

    /// <summary>Populated during enrollment; not the API key itself (that lives in DPAPI).</summary>
    public int CollectorId { get; set; }

    /// <summary>
    /// BIOS UUID captured at enrollment time.  Used for clone detection:
    /// if the current BIOS UUID differs from this value, the agent re-enrolls.
    /// </summary>
    public string? EnrolledBiosUuid { get; set; }

    // ── Intervals (seconds) ─────────────────────────────────────────────────
    public int HeartbeatIntervalSeconds { get; set; } = 300;       // 5 min
    public int InventorySyncIntervalSeconds { get; set; } = 14400; // 4 hr
    public int PerformanceIntervalSeconds { get; set; } = 300;     // 5 min
    public int EventLogIntervalSeconds { get; set; } = 60;         // 1 min

    // ── Offline queue retention (what the Collector keeps while the server is unreachable) ──
    /// <summary>At most this many queued items (oldest dropped first and reported). 0 = no limit.</summary>
    public int QueueMaxItems { get; set; } = 20000;
    /// <summary>At most this many megabytes of queued payloads. 0 = no limit.</summary>
    public int QueueMaxMegabytes { get; set; } = 256;
    /// <summary>Queued items older than this many days are dropped (reported). 0 = no limit.</summary>
    public int QueueMaxAgeDays { get; set; } = 14;

    /// <summary>Per-module overrides of the inventory cycle (module → seconds, clamped 300..86400). Empty = every module runs every cycle. Managed from the panel; the last server value is kept here so a restart keeps the schedule.</summary>
    public Dictionary<string, int> ModuleIntervalSeconds { get; set; } = new();

    /// <summary>
    /// Delta synchronisation (1.3.0): send only modules whose content changed since the server last acknowledged them.
    /// false = every inventory cycle sends everything (the 1.2.0 behaviour). A server without delta support turns it off by itself.
    /// </summary>
    public bool DeltaSyncEnabled { get; set; } = true;

    /// <summary>Group Policy override (runtime-only, never saved): wins over <see cref="DeltaSyncEnabled"/> when configured.</summary>
    [JsonIgnore]
    public bool? DeltaSyncPolicy { get; set; }

    [JsonIgnore]
    public bool EffectiveDeltaSync => DeltaSyncPolicy ?? DeltaSyncEnabled;

    /// <summary>A complete inventory is sent at least this often even when nothing changed (20 h: below the server's 24 h trust window).</summary>
    public int FullSyncIntervalSeconds { get; set; } = 72000;

    /// <summary>Consecutive missed heartbeats before offline alarm is raised.</summary>
    public int OfflineThresholdMissedHeartbeats { get; set; } = 3;

    // ── Modules ─────────────────────────────────────────────────────────────
    public ModulesConfig Modules { get; set; } = new();

    /// <summary>DLP (metadata-only monitoring: print jobs, USB, file movement). OFF by default; each source is switchable on its own.</summary>
    public LiderCollector.Dlp.DlpConfig Dlp { get; set; } = new();

    // ── Auto-update ─────────────────────────────────────────────────────────
    /// <summary>Running agent version. Sent in heartbeat so server can target updates.</summary>
    public string AgentVersion { get; set; } = AppVersion.Current;

    /// <summary>Update channel this collector is subscribed to: stable, pilot, beta.</summary>
    public string UpdateChannel { get; set; } = "stable";

    /// <summary>Runtime-only: path to %ProgramData%\LiderCollector\. Set by Program.cs at startup.</summary>
    [JsonIgnore]
    public string DataPath { get; set; } = string.Empty;

    // ── Logging ─────────────────────────────────────────────────────────────
    public string LogLevel { get; set; } = "Information";

    public class ModulesConfig
    {
        public bool System { get; set; } = true;
        public bool Software { get; set; } = true;
        public bool Performance { get; set; } = true;
        public bool EventLog { get; set; } = true;
        public bool WindowsUpdate { get; set; } = true;
        /// <summary>Windows service inventory (added in 1.2.0). On by default: an older collector.json without this key gets it too.</summary>
        public bool Services { get; set; } = true;
        public bool Ad { get; set; } = false;
        public bool HyperV { get; set; } = false;
        public bool Vmware { get; set; } = false;
    }

    // ── VMware connection (if Modules.Vmware = true) ─────────────────────
    public VmwareConfig? Vmware { get; set; }

    public class VmwareConfig
    {
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; } = 443;
        public string Username { get; set; } = string.Empty;
        // Password stored in SecureStorage under key "vmware_password"
    }

    // ── Factory ─────────────────────────────────────────────────────────────
    public static CollectorConfig Load(string filePath)
    {
        CollectorConfig cfg;
        if (File.Exists(filePath))
        {
            string json = File.ReadAllText(filePath);
            cfg = JsonSerializer.Deserialize<CollectorConfig>(json, _jsonOpts)
                  ?? new CollectorConfig();
        }
        else
        {
            cfg = new CollectorConfig();
        }
        cfg._filePath = filePath;
        return cfg;
    }

    public void Save()
    {
        if (string.IsNullOrEmpty(_filePath))
            throw new InvalidOperationException("Config file path not set.");
        string json = JsonSerializer.Serialize(this, _jsonOpts);
        File.WriteAllText(_filePath, json);
    }

    public bool IsEnrolled => CollectorId > 0;
}
