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

    /// <summary>
    /// Integration Services state of a running VM from the heartbeat component's OperationalStatus values (Msvm_HeartbeatComponent): 2 = OK, 12 = lost communication,
    /// 13 = lost communication, 12 = no contact, anything else = error. Words match the server vocabulary (ok / lostcommunication / nocontact / error). Null when the VM is not running or no value was read:
    /// an unknown state is never reported as healthy.
    /// </summary>
    public static string? IntegrationServicesState(bool running, IEnumerable<int>? heartbeatOperationalStatus)
    {
        if (!running || heartbeatOperationalStatus is null) return null;
        var s = heartbeatOperationalStatus.ToList();
        if (s.Count == 0) return null;
        if (s.Contains(2)) return "ok";
        if (s.Contains(13)) return "lostcommunication";   // CIM OperationalStatus: 12 = No Contact, 13 = Lost Communication
        if (s.Contains(12)) return "nocontact";
        return "error";
    }

    /// <summary>Uptime in seconds from OnTimeInMilliseconds of a running VM. Null for a stopped VM or an unreadable / negative value.</summary>
    public static long? UptimeSeconds(bool running, long? onTimeMs) => !running || onTimeMs is null || onTimeMs < 0 ? null : onTimeMs.Value / 1000;

    /// <summary>
    /// Hyper-V Replica state of a VM (Msvm_ComputerSystem.ReplicationState / ReplicationHealth). Null when replication is not configured (state 0 or unreadable): a VM without
    /// replication has no replica status, it is not "healthy". Health: 1 normal, 2 warning, 3 critical, anything else unknown.
    /// </summary>
    public static (string State, string Health)? Replication(int? state, int? health)
    {
        if (state is null || state == 0) return null;
        string st = state switch
        {
            1 => "ready", 2 => "initial_pending", 3 => "replicating", 4 => "synchronized", 5 => "recovered", 6 => "committed", 7 => "suspended", 8 => "critical",
            9 => "resync_pending", 10 => "resynchronizing", 11 => "resync_suspended", 12 => "failover_in_progress", 13 => "failback_in_progress", 14 => "failback_complete", _ => "unknown",
        };
        string h = health switch { 1 => "normal", 2 => "warning", 3 => "critical", _ => "unknown" };
        if (st is "critical" or "suspended" or "resync_suspended" && h == "unknown") h = "critical";
        return (st, h);
    }

    // ── Virtual disks, host storage, cluster ─────────────────────────────────────────────────

    /// <summary>
    /// Reads MaxInternalSize (the capacity allocated to the guest), Type (2 fixed, 3 dynamic, 4 differencing) and ParentPath out of the CIM-XML text that
    /// Msvm_ImageManagementService.GetVirtualHardDiskSettingData returns. Anything missing or malformed is null; a broken document yields all nulls, never an exception.
    /// </summary>
    public static (long? MaxBytes, int? Type, string? ParentPath) ParseVhdSetting(string? cimXml)
    {
        if (string.IsNullOrWhiteSpace(cimXml)) return (null, null, null);
        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(cimXml);
            string? Prop(string name) => doc.Descendants().Where(e => e.Name.LocalName == "PROPERTY" && (string?)e.Attribute("NAME") == name)
                .Select(e => e.Elements().FirstOrDefault(v => v.Name.LocalName == "VALUE")?.Value).FirstOrDefault();
            long? max = long.TryParse(Prop("MaxInternalSize"), NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m > 0 ? m : null;
            int? type = int.TryParse(Prop("Type"), NumberStyles.None, CultureInfo.InvariantCulture, out var t) ? t : null;
            string? parent = Prop("ParentPath");
            return (max, type, string.IsNullOrWhiteSpace(parent) ? null : parent.Trim());
        }
        catch { return (null, null, null); }
    }

    /// <summary>Allocated capacity (GB) and the real file size (GB) of one virtual disk. Thin = the file is smaller than the capacity (dynamic / differencing); unknown values stay null.</summary>
    public static (double? SizeGb, double? UsedGb, bool Thin) DiskSizes(long? maxBytes, long? fileBytes)
    {
        double? size = maxBytes is > 0 ? Math.Round(maxBytes.Value / 1_073_741_824.0, 2) : null;
        double? used = fileBytes is >= 0 ? Math.Round(fileBytes.Value / 1_073_741_824.0, 2) : null;
        bool thin = maxBytes is > 0 && fileBytes is >= 0 && fileBytes < maxBytes;
        return (size, used, thin);
    }

    /// <summary>The volume (drive letter or mount point such as a Cluster Shared Volume) that holds <paramref name="path"/>: the volume with the longest matching name. Null when none matches.</summary>
    public static (string Name, long? Capacity, long? Free)? VolumeFor(string? path, IEnumerable<(string Name, long? Capacity, long? Free)> volumes)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string p = path.Trim().Replace('/', '\\');
        (string Name, long? Capacity, long? Free)? best = null;
        foreach (var v in volumes)
        {
            if (string.IsNullOrWhiteSpace(v.Name)) continue;
            string n = v.Name.Trim().Replace('/', '\\');
            if (!n.EndsWith('\\')) n += "\\";
            if (p.StartsWith(n, StringComparison.OrdinalIgnoreCase) && (best is null || n.Length > best.Value.Name.Length)) best = (n, v.Capacity, v.Free);
        }
        return best;
    }

    /// <summary>Datastore kind of a Hyper-V volume: a Cluster Shared Volume lives under ClusterStorage, everything else is a local NTFS / ReFS volume.</summary>
    public static string VolumeKind(string? volumeName) =>
        volumeName is not null && volumeName.Contains("\\ClusterStorage\\", StringComparison.OrdinalIgnoreCase) ? "CSV" : "local";

    /// <summary>
    /// The storage volumes that really hold VM disks, as datastores: one entry per volume that at least one disk lives on, with capacity and free space as Windows reports them
    /// (null when unknown, never 0) and the number of distinct VMs using it.
    /// </summary>
    public static List<VirtDatastoreData> Datastores(IEnumerable<VirtVmData> vms, IEnumerable<(string Name, long? Capacity, long? Free)> volumes)
    {
        var vols = volumes.ToList();
        var users = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var vm in vms)
            foreach (var d in vm.Disks)
                if (!string.IsNullOrEmpty(d.DatastoreId)) (users.TryGetValue(d.DatastoreId, out var set) ? set : users[d.DatastoreId] = new HashSet<string>()).Add(vm.VmUuid);
        var list = new List<VirtDatastoreData>();
        foreach (var (id, set) in users.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var v = vols.FirstOrDefault(x => string.Equals(x.Name.EndsWith('\\') ? x.Name : x.Name + "\\", id, StringComparison.OrdinalIgnoreCase));
            list.Add(new VirtDatastoreData
            {
                DatastoreId = id, Name = id.TrimEnd('\\'), Type = VolumeKind(id),
                CapacityGb = v.Capacity is > 0 ? Math.Round(v.Capacity.Value / 1_073_741_824.0, 2) : null,
                FreeGb = v.Free is >= 0 && v.Capacity is > 0 ? Math.Round(v.Free.Value / 1_073_741_824.0, 2) : null,
                VmCount = set.Count, Accessible = true,
            });
        }
        return list;
    }

    /// <summary>Failover Cluster node state (MSCluster_Node.State): 0 up, 1 down, 2 paused, 3 joining; anything else (or unreadable) is unknown.</summary>
    public static string ClusterNodeState(int? state) => state switch { 0 => "up", 1 => "down", 2 => "paused", 3 => "joining", _ => "unknown" };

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
