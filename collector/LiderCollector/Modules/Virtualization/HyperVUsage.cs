using System.Globalization;

namespace LiderCollector.Modules.Virtualization;

/// <summary>
/// Pure calculations behind the Hyper-V usage numbers (the WMI reads themselves are in <see cref="HyperVModule"/>). Nothing here touches the machine, so every rule is tested with fixtures.
/// Honest by construction: a number that cannot be derived is null (never 0), and a VM that is not running has no usage.
/// </summary>
public static class HyperVUsage
{
    /// <summary>
    /// Average CPU load of ONE VM (percent of its virtual processors) from the "Hyper-V Hypervisor Virtual Processor" counters. Counter instances are named
    /// <c>VMNAME:Hv VP 0</c>, <c>VMNAME:Hv VP 1</c> ...; the root partition is <c>Root VP n</c> and is never a VM. Null when the VM has no instance (not running / counters off).
    /// </summary>
    public static double? VmCpuPercent(IEnumerable<(string Instance, double Percent)> virtualProcessors, string vmName)
    {
        string prefix = vmName + ":Hv VP ";
        var mine = virtualProcessors.Where(v => v.Instance.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && int.TryParse(v.Instance[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .Select(v => Math.Clamp(v.Percent, 0, 100)).ToList();
        return mine.Count == 0 ? null : Math.Round(mine.Average(), 1);
    }

    /// <summary>MHz a VM is using: its average load times the MHz of the virtual processors it owns. Null when the load or the clock is unknown.</summary>
    public static long? VmCpuMhz(double? percent, int? vcpuCount, long? coreMhz) =>
        percent is null || vcpuCount is not > 0 || coreMhz is not > 0 ? null : (long)Math.Round(percent.Value / 100.0 * vcpuCount.Value * coreMhz.Value);

    /// <summary>MHz the whole host is using, from the hypervisor's logical processor load (percent) and the host's total MHz (cores x clock).</summary>
    public static long? HostCpuMhz(double? percent, long? totalMhz) =>
        percent is null || totalMhz is not > 0 ? null : (long)Math.Round(Math.Clamp(percent.Value, 0, 100) / 100.0 * totalMhz.Value);

    /// <summary>Host memory in use (GB) from Win32_OperatingSystem: total visible minus free, both in KB. Null when either is unknown or the numbers do not make sense.</summary>
    public static double? HostRamUsedGb(long? totalVisibleKb, long? freeKb) =>
        totalVisibleKb is not > 0 || freeKb is null || freeKb < 0 || freeKb > totalVisibleKb ? null : Math.Round((totalVisibleKb.Value - freeKb.Value) / 1024.0 / 1024.0, 2);

    /// <summary>
    /// Disk space (GB) taken by a snapshot's differencing disk: only <c>.avhdx</c> / <c>.avhd</c> files count. A base VHDX is the VM's disk, not snapshot data, and is never attributed to a snapshot.
    /// Null when the snapshot has no differencing disk we could measure.
    /// </summary>
    public static double? SnapshotDeltaGb(IEnumerable<string?> hostResourcePaths, Func<string, long?> sizeOf)
    {
        long total = 0; bool any = false;
        foreach (var p in hostResourcePaths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            string path = p.Trim();
            if (!(path.EndsWith(".avhdx", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".avhd", StringComparison.OrdinalIgnoreCase))) continue;
            if (sizeOf(path) is long size && size >= 0) { total += size; any = true; }
        }
        return any ? Math.Round(total / 1_073_741_824.0, 2) : null;
    }
}
