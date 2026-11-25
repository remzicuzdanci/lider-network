namespace LiderCollector.Core;

/// <summary>
/// Per-module collection intervals for the inventory modules (system, network, software, windows_update, services).
///
/// Compatible with delta sync by construction: a module that is not due is simply NOT collected in that cycle, so it is absent from the cycle's result set — delta sync then neither
/// sends it nor reports it as unchanged, and the server keeps what it already holds. Nothing here touches fingerprints or the acknowledged cache.
/// Default (no override): every module runs every inventory cycle, exactly as before 1.8.0.
/// Intervals are clamped to <see cref="MinSeconds"/>..<see cref="MaxSeconds"/> (the server's "stale after 48 h" rule needs a module to report at least daily).
/// Performance and the event log keep their own schedules (PerformanceIntervalSeconds / EventLogIntervalSeconds).
/// </summary>
public sealed class ModuleSchedule
{
    public const int MinSeconds = 300;
    public const int MaxSeconds = 86400;
    public static readonly string[] Schedulable = { "system", "network", "software", "windows_update", "services" };
    private const int SlackSeconds = 10;   // loop jitter must not push a module to the next tick

    private readonly Func<DateTime> _now;
    private readonly object _lock = new();
    private Dictionary<string, int> _overrides = new();
    private readonly Dictionary<string, DateTime> _lastRun = new();

    public ModuleSchedule(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.UtcNow);

    /// <summary>Keeps only known schedulable modules with a positive interval, clamped to the allowed range. Anything else (unknown module, zero, negative) is dropped: that module runs every cycle.</summary>
    public static Dictionary<string, int> Sanitize(IDictionary<string, int>? raw)
    {
        var o = new Dictionary<string, int>();
        if (raw is null) return o;
        foreach (var (k, v) in raw)
            if (Schedulable.Contains(k, StringComparer.Ordinal) && v > 0) o[k] = Math.Clamp(v, MinSeconds, MaxSeconds);
        return o;
    }

    public IReadOnlyDictionary<string, int> Overrides { get { lock (_lock) return new Dictionary<string, int>(_overrides); } }

    /// <summary>Replaces the overrides (sanitised). Returns true when they changed.</summary>
    public bool SetOverrides(IDictionary<string, int>? raw)
    {
        var n = Sanitize(raw);
        lock (_lock)
        {
            bool same = n.Count == _overrides.Count && n.All(kv => _overrides.TryGetValue(kv.Key, out var v) && v == kv.Value);
            _overrides = n;
            return !same;
        }
    }

    /// <summary>The interval a module runs at: its override, else the inventory cycle length.</summary>
    public int IntervalFor(string module, int inventoryCycleSeconds)
    {
        lock (_lock) return _overrides.TryGetValue(module, out var v) ? v : inventoryCycleSeconds;
    }

    /// <summary>A module that never ran in this process is due (a restart always collects everything); otherwise it is due when its interval has elapsed.</summary>
    public bool IsDue(string module, int inventoryCycleSeconds)
    {
        lock (_lock)
        {
            if (!_lastRun.TryGetValue(module, out var last)) return true;
            int interval = _overrides.TryGetValue(module, out var v) ? v : inventoryCycleSeconds;
            return (_now() - last).TotalSeconds >= Math.Max(0, interval - SlackSeconds);
        }
    }

    public void MarkRun(string module) { lock (_lock) _lastRun[module] = _now(); }

    /// <summary>How often the inventory loop has to wake up: the shortest interval in play (never below the minimum), so a module with a short interval is not held back by a long cycle.</summary>
    public int TickSeconds(int inventoryCycleSeconds)
    {
        lock (_lock)
        {
            int t = inventoryCycleSeconds;
            foreach (var v in _overrides.Values) t = Math.Min(t, v);
            return Math.Max(MinSeconds, t);
        }
    }
}
