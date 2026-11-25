using Microsoft.Extensions.Logging;
using System.Management;

namespace LiderCollector.Modules.Virtualization;

/// <summary>
/// Collects Hyper-V inventory via WMI namespace root\virtualization\v2 on the LOCAL host.
/// The Site Collector must run on (or have WinRM access to) the Hyper-V server.
/// Read-only — never modifies any VM, GPO, service, or host configuration.
/// </summary>
public sealed class HyperVModule : IVirtualizationModule
{
    private readonly ILogger<HyperVModule> _log;
    public string Name => "hyperv";

    public HyperVModule(ILogger<HyperVModule> log) => _log = log;

    public bool IsAvailable()
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\virtualization\v2");
            scope.Connect();
            return true;
        }
        catch { return false; }
    }

    public Task<object?> RunAsync(CancellationToken ct)
    {
        if (!IsAvailable())
        {
            _log.LogDebug("Hyper-V WMI namespace not found — skipping.");
            return Task.FromResult<object?>(null);
        }

        try
        {
            var scope = new ManagementScope(@"\\.\root\virtualization\v2");
            scope.Connect();

            var payload = new VirtSyncPayload
            {
                Platform      = "hyperv",
                ConnectionRef = System.Net.Dns.GetHostName(),
                CollectedAt   = DateTime.UtcNow.ToString("O"),
                SyncType      = "full",
            };

            var volumes = ReadVolumes();
            payload.Hosts.Add(CollectLocalHost(scope));
            payload.VMs.AddRange(CollectVMs(scope, volumes));
            payload.Datastores.AddRange(HyperVUsage.Datastores(payload.VMs, volumes));   // the volumes that really hold VM disks (local volumes and Cluster Shared Volumes)
            payload.Networks.AddRange(CollectNetworks(scope));

            _log.LogInformation("Hyper-V: {Hosts} host, {VMs} VMs, {Stores} storage volumes, {Nets} networks.",
                payload.Hosts.Count, payload.VMs.Count, payload.Datastores.Count, payload.Networks.Count);

            return Task.FromResult<object?>(payload);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "HyperVModule failed");
            return Task.FromResult<object?>(null);
        }
    }

    // ── Host (this machine acting as Hyper-V server) ──────────────────────────

    private static VirtHostData CollectLocalHost(ManagementScope scope)
    {
        var host = new VirtHostData
        {
            PlatformId = System.Net.Dns.GetHostName(),
            Name       = System.Net.Dns.GetHostName(),
            Fqdn       = System.Net.Dns.GetHostEntry("").HostName,
            Status     = "connected",
        };

        // CPU info
        try
        {
            using var cs = new ManagementObjectSearcher(
                @"root\cimv2", "SELECT NumberOfLogicalProcessors,NumberOfCores FROM Win32_ComputerSystem");
            var mo = cs.Get().Cast<ManagementObject>().FirstOrDefault();
            if (mo != null)
            {
                host.CpuCoresTotal = Convert.ToInt32(mo["NumberOfCores"] ?? 0);
                host.CpuThreadsTotal = Convert.ToInt32(mo["NumberOfLogicalProcessors"] ?? 0);
            }
        }
        catch { }

        try
        {
            using var cs = new ManagementObjectSearcher(
                @"root\cimv2", "SELECT Name,MaxClockSpeed FROM Win32_Processor");
            var mo = cs.Get().Cast<ManagementObject>().FirstOrDefault();
            if (mo != null)
            {
                host.CpuModel = mo["Name"]?.ToString()?.Trim();
                long maxMhz = Convert.ToInt64(mo["MaxClockSpeed"] ?? 0);
                host.CpuTotalMhz = (host.CpuThreadsTotal ?? 1) * maxMhz;
            }
        }
        catch { }

        // RAM
        try
        {
            using var cs = new ManagementObjectSearcher(
                @"root\cimv2", "SELECT TotalPhysicalMemory FROM Win32_ComputerSystem");
            var mo = cs.Get().Cast<ManagementObject>().FirstOrDefault();
            if (mo != null)
                host.RamTotalGb = Math.Round(Convert.ToInt64(mo["TotalPhysicalMemory"]) / (1024.0 * 1024 * 1024), 1);
        }
        catch { }

        // Live usage (read-only counters). The hypervisor's logical processor load is the right number on a Hyper-V host (the root partition alone would under-report). Null when unavailable.
        try { host.CpuUsageMhz = HyperVUsage.HostCpuMhz(ReadPerfPercent("Win32_PerfFormattedData_HvStats_HyperVHypervisorLogicalProcessor", "_Total"), host.CpuTotalMhz); } catch { }
        try
        {
            using var os = new ManagementObjectSearcher(@"root\cimv2","SELECT TotalVisibleMemorySize,FreePhysicalMemory FROM Win32_OperatingSystem");
            var mo = os.Get().Cast<ManagementObject>().FirstOrDefault();
            if (mo != null) host.RamUsageGb = HyperVUsage.HostRamUsedGb(Convert.ToInt64(mo["TotalVisibleMemorySize"]), Convert.ToInt64(mo["FreePhysicalMemory"]));
        }
        catch { }

        // Hyper-V version
        try
        {
            using var cs = new ManagementObjectSearcher(
                scope, new ObjectQuery("SELECT Version FROM Msvm_VirtualSystemManagementService"));
            var mo = cs.Get().Cast<ManagementObject>().FirstOrDefault();
            if (mo != null)
                host.HypervisorVersion = mo["Version"]?.ToString();
        }
        catch { }

        ReadCluster(host);

        return host;
    }

    /// <summary>
    /// Failover Cluster membership of this host (root\MSCluster, read-only). A host that is not clustered, or where the cluster service / namespace is absent, simply gets no cluster fields.
    /// </summary>
    private static void ReadCluster(VirtHostData host)
    {
        try
        {
            var cs = new ManagementScope(@"\\.\root\MSCluster");
            cs.Connect();
            using var c = new ManagementObjectSearcher(cs, new ObjectQuery("SELECT Name FROM MSCluster_Cluster"));
            string? name = c.Get().Cast<ManagementObject>().Select(o => o["Name"]?.ToString()).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            if (name is null) return;
            host.ClusterName = name;
            var nodes = new List<Dictionary<string, object?>>();
            using var n = new ManagementObjectSearcher(cs, new ObjectQuery("SELECT Name,State FROM MSCluster_Node"));
            foreach (ManagementObject o in n.Get())
            {
                int? st = null; try { st = Convert.ToInt32(o["State"]); } catch { }
                nodes.Add(new Dictionary<string, object?> { ["name"] = o["Name"]?.ToString(), ["state"] = HyperVUsage.ClusterNodeState(st) });
            }
            host.PlatformData = new Dictionary<string, object?> { ["cluster"] = new Dictionary<string, object?> { ["name"] = name, ["nodes"] = nodes } };
        }
        catch { }
    }

    /// <summary>Local and mounted volumes (Win32_Volume: drive letters and mount points such as C:\ClusterStorage\Volume1\) with capacity and free bytes. Empty when unreadable.</summary>
    private static List<(string Name, long? Capacity, long? Free)> ReadVolumes()
    {
        var list = new List<(string, long?, long?)>();
        try
        {
            using var s = new ManagementObjectSearcher(@"root\cimv2", "SELECT Name,Capacity,FreeSpace,DriveType FROM Win32_Volume");
            foreach (ManagementObject o in s.Get())
            {
                string? name = o["Name"]?.ToString();
                if (string.IsNullOrWhiteSpace(name) || name.StartsWith(@"\\?\", StringComparison.Ordinal)) continue;   // volumes without a mount point have no path a VM disk could use
                long? cap = null, free = null;
                try { cap = Convert.ToInt64(o["Capacity"]); } catch { }
                try { free = Convert.ToInt64(o["FreeSpace"]); } catch { }
                list.Add((name, cap is > 0 ? cap : null, free is >= 0 ? free : null));
            }
        }
        catch { }
        return list;
    }

    // ── Virtual machines ──────────────────────────────────────────────────────

    private List<VirtVmData> CollectVMs(ManagementScope scope, List<(string Name, long? Capacity, long? Free)> volumes)
    {
        var vms = new List<VirtVmData>();
        var vpRows = ReadVirtualProcessorLoad();
        var memRows = ReadVmAssignedMemory();
        long perVcpuMhz = ReadCoreMhz();

        using var searcher = new ManagementObjectSearcher(scope,
            new ObjectQuery(
                "SELECT Name,ElementName,EnabledState,Description FROM Msvm_ComputerSystem " +
                "WHERE Caption='Virtual Machine'"));

        foreach (ManagementObject vm in searcher.Get())
        {
            string vmGuid = vm["Name"]?.ToString() ?? Guid.NewGuid().ToString();
            string vmName = vm["ElementName"]?.ToString() ?? vmGuid;
            int state = Convert.ToInt32(vm["EnabledState"] ?? 0);

            var data = new VirtVmData
            {
                VmUuid     = vmGuid,
                Name       = vmName,
                PowerState = StateToString(state),
                HostPlatformId = System.Net.Dns.GetHostName(),
            };

            EnrichVmResources(scope, vmGuid, data);
            EnrichVmBiosUuid(scope, vmGuid, data);
            EnrichVmDisks(scope, vmGuid, data, volumes);
            EnrichVmSnapshots(scope, vmGuid, data);
            EnrichVmNics(scope, vmGuid, data);
            EnrichVmGuestInfo(scope, vmGuid, data);
            EnrichVmHealth(scope, vm, vmGuid, state == 2, data);
            if (state == 2)   // running: a stopped VM has no usage (null, never 0)
            {
                data.CpuUsageMhz = HyperVUsage.VmCpuMhz(HyperVUsage.VmCpuPercent(vpRows, vmName), data.VcpuCount, perVcpuMhz);
                if (memRows.TryGetValue(vmName, out var mb)) data.RamUsageMb = mb;
            }

            vms.Add(data);
        }

        return vms;
    }

    /// <summary>
    /// Integration Services state (heartbeat component), uptime and Hyper-V Replica state of one VM. All read-only; every value is null when it cannot be read.
    /// Uptime and replica travel in platform_data (the server stores them as reported).
    /// </summary>
    private void EnrichVmHealth(ManagementScope scope, ManagementObject vm, string vmGuid, bool running, VirtVmData data)
    {
        try
        {
            vm.Get();   // the search above selected only a few properties
            var statuses = new List<int>();
            using (var hb = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT OperationalStatus FROM Msvm_HeartbeatComponent WHERE SystemName='{vmGuid}'")))
                foreach (ManagementObject h in hb.Get())
                    if (h["OperationalStatus"] is ushort[] os) statuses.AddRange(os.Select(x => (int)x));
            data.ToolsStatus = HyperVUsage.IntegrationServicesState(running, statuses);

            long? onTime = vm["OnTimeInMilliseconds"] is { } ot ? Convert.ToInt64(ot) : null;
            var pd = data.PlatformData ??= new Dictionary<string, object?>();
            if (HyperVUsage.UptimeSeconds(running, onTime) is long up) pd["uptime_seconds"] = up;

            int? rs = vm["ReplicationState"] is { } r1 ? Convert.ToInt32(r1) : null;
            int? rh = vm["ReplicationHealth"] is { } r2 ? Convert.ToInt32(r2) : null;
            if (HyperVUsage.Replication(rs, rh) is { } rep)
            {
                string? last = null;
                if (vm["LastReplicationTime"]?.ToString() is { Length: > 0 } lr) { try { last = ManagementDateTimeConverter.ToDateTime(lr).ToUniversalTime().ToString("O"); } catch { } }
                pd["replication"] = new Dictionary<string, object?> { ["state"] = rep.State, ["health"] = rep.Health, ["last_replication_at"] = last };
            }
        }
        catch (Exception ex) { _log.LogDebug(ex, "Hyper-V health read failed for VM {Vm}", vmGuid); }
    }

    /// <summary>Percent value of one instance of a Win32_PerfFormattedData class (counters are read-only). Null when the class or instance does not exist.</summary>
    private static double? ReadPerfPercent(string wmiClass, string instance)
    {
        using var s = new ManagementObjectSearcher(@"root\cimv2", $"SELECT Name,PercentTotalRunTime FROM {wmiClass} WHERE Name='{instance}'");
        var mo = s.Get().Cast<ManagementObject>().FirstOrDefault();
        return mo?["PercentTotalRunTime"] is { } v ? Convert.ToDouble(v) : null;
    }

    /// <summary>Load of every virtual processor of every running VM: instance name ("VM:Hv VP 0") and percent. Empty when the counters are not available.</summary>
    private static List<(string Instance, double Percent)> ReadVirtualProcessorLoad()
    {
        var rows = new List<(string, double)>();
        try
        {
            using var s = new ManagementObjectSearcher(@"root\cimv2", "SELECT Name,PercentTotalRunTime FROM Win32_PerfFormattedData_HvStats_HyperVHypervisorVirtualProcessor");
            foreach (ManagementObject mo in s.Get())
                if (mo["Name"] is string n && mo["PercentTotalRunTime"] is { } v) rows.Add((n, Convert.ToDouble(v)));
        }
        catch { }
        return rows;
    }

    /// <summary>Memory currently assigned to each running VM (MB), by VM name, from the Hyper-V dynamic memory counters. Empty when unavailable.</summary>
    private static Dictionary<string, long> ReadVmAssignedMemory()
    {
        var rows = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var s = new ManagementObjectSearcher(@"root\cimv2", "SELECT Name,PhysicalMemory FROM Win32_PerfFormattedData_BalancerStats_HyperVDynamicMemoryVM");
            foreach (ManagementObject mo in s.Get())
                if (mo["Name"] is string n && mo["PhysicalMemory"] is { } v) rows[n] = Convert.ToInt64(v);
        }
        catch { }
        return rows;
    }

    private static long ReadCoreMhz()
    {
        try
        {
            using var s = new ManagementObjectSearcher(@"root\cimv2", "SELECT MaxClockSpeed FROM Win32_Processor");
            var mo = s.Get().Cast<ManagementObject>().FirstOrDefault();
            return mo != null ? Convert.ToInt64(mo["MaxClockSpeed"] ?? 0) : 0;
        }
        catch { return 0; }
    }

    private static void EnrichVmResources(ManagementScope scope, string vmGuid, VirtVmData data)
    {
        try
        {
            using var s = new ManagementObjectSearcher(scope,
                new ObjectQuery($"SELECT Limit FROM Msvm_MemorySettingData " +
                                $"WHERE InstanceID LIKE 'Microsoft:{vmGuid}%'"));
            var mo = s.Get().Cast<ManagementObject>().FirstOrDefault();
            if (mo != null) data.RamMb = Convert.ToInt64(mo["Limit"] ?? 0);
        }
        catch { }

        try
        {
            using var s = new ManagementObjectSearcher(scope,
                new ObjectQuery($"SELECT VirtualQuantity FROM Msvm_ProcessorSettingData " +
                                $"WHERE InstanceID LIKE 'Microsoft:{vmGuid}%'"));
            var mo = s.Get().Cast<ManagementObject>().FirstOrDefault();
            if (mo != null) data.VcpuCount = Convert.ToInt32(mo["VirtualQuantity"] ?? 0);
        }
        catch { }
    }

    private static void EnrichVmBiosUuid(ManagementScope scope, string vmGuid, VirtVmData data)
    {
        try
        {
            // Msvm_BIOSElement contains the BIOS UUID visible to the guest OS
            using var s = new ManagementObjectSearcher(scope,
                new ObjectQuery($"SELECT BIOSSerialNumber FROM Msvm_BIOSElement " +
                                $"WHERE SystemName='{vmGuid}'"));
            var mo = s.Get().Cast<ManagementObject>().FirstOrDefault();
            if (mo != null)
            {
                var serial = mo["BIOSSerialNumber"]?.ToString();
                if (!string.IsNullOrWhiteSpace(serial))
                    data.BiosUuid = serial.Trim();
            }
        }
        catch { }
    }

    /// <summary>Capacity allocated to the guest by one VHD/VHDX: Msvm_ImageManagementService.GetVirtualHardDiskSettingData (read-only query). Null when it cannot be read.</summary>
    private static (long? MaxBytes, int? Type, string? ParentPath) ReadVhdSetting(ManagementScope scope, string path)
    {
        try
        {
            using var svc = new ManagementClass(scope, new ManagementPath("Msvm_ImageManagementService"), null);
            foreach (ManagementObject s in svc.GetInstances())
            {
                var args = s.GetMethodParameters("GetVirtualHardDiskSettingData");
                args["Path"] = path;
                var res = s.InvokeMethod("GetVirtualHardDiskSettingData", args, null);
                return HyperVUsage.ParseVhdSetting(res?["SettingData"]?.ToString());
            }
        }
        catch { }
        return (null, null, null);
    }

    private static void EnrichVmDisks(ManagementScope scope, string vmGuid, VirtVmData data, List<(string Name, long? Capacity, long? Free)> volumes)
    {
        try
        {
            // Msvm_StorageAllocationSettingData for VHD/VHDX paths
            using var s = new ManagementObjectSearcher(scope,
                new ObjectQuery(
                    $"SELECT HostResource,Caption,VirtualQuantityUnits FROM Msvm_StorageAllocationSettingData " +
                    $"WHERE InstanceID LIKE 'Microsoft:{vmGuid}%' AND ResourceType=17"));

            foreach (ManagementObject disk in s.Get())
            {
                string[]? hostRes = disk["HostResource"] as string[];
                string path = hostRes?.FirstOrDefault() ?? "";
                if (string.IsNullOrEmpty(path)) continue;

                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is not (".vhd" or ".vhdx")) continue;          // pass-through / ISO / floppy resources are not virtual disks
                var (maxBytes, _, _) = ReadVhdSetting(scope, path);
                var (sizeGb, usedGb, thin) = HyperVUsage.DiskSizes(maxBytes, SizeOnDisk(path));
                data.Disks.Add(new VirtDiskData
                {
                    Label           = Path.GetFileName(path),
                    DiskType        = ext.TrimStart('.'),
                    DatastoreId     = HyperVUsage.VolumeFor(path, volumes)?.Name,
                    SizeGb          = sizeGb,        // capacity allocated to the guest (null when it could not be read)
                    UsedGb          = usedGb,        // real size of the file on the host
                    ThinProvisioned = thin,
                });
            }
        }
        catch { }
    }

    private static long? SizeOnDisk(string path)
    {
        try { var f = new FileInfo(path); return f.Exists ? f.Length : null; }
        catch { return null; }
    }

    private static void EnrichVmSnapshots(ManagementScope scope, string vmGuid, VirtVmData data)
    {
        try
        {
            using var s = new ManagementObjectSearcher(scope,
                new ObjectQuery(
                    $"SELECT ElementName,CreationTime FROM Msvm_VirtualSystemSettingData " +
                    $"WHERE VirtualSystemType='Microsoft:Hyper-V:Snapshot:Realized' " +
                    $"AND SystemName='{vmGuid}'"));

            DateTime? oldest = null;
            foreach (ManagementObject snap in s.Get())
            {
                string? createdRaw = snap["CreationTime"]?.ToString();
                DateTime? created = null;
                if (createdRaw != null &&
                    ManagementDateTimeConverter.ToDateTime(createdRaw) is DateTime dt)
                {
                    created = dt.ToUniversalTime();
                    if (oldest == null || created < oldest) oldest = created;
                }

                // size = the snapshot's differencing disk (.avhdx) on the host; a base disk is never attributed to a snapshot; null when it cannot be measured
                double? sizeGb = null;
                try
                {
                    using var disks = new ManagementObjectSearcher(scope, new ObjectQuery(
                        $"ASSOCIATORS OF {{{snap.Path.Path}}} WHERE AssocClass=Msvm_VirtualSystemSettingDataComponent ResultClass=Msvm_StorageAllocationSettingData"));
                    var paths = new List<string?>();
                    foreach (ManagementObject sa in disks.Get())
                        if (sa["HostResource"] is string[] hr) paths.AddRange(hr);
                    sizeGb = HyperVUsage.SnapshotDeltaGb(paths, SizeOnDisk);
                }
                catch { }

                data.Snapshots.Add(new VirtSnapshotData
                {
                    Name      = snap["ElementName"]?.ToString(),
                    CreatedAt = created?.ToString("O"),
                    SizeGb    = sizeGb,
                });
            }

            data.SnapshotCount = data.Snapshots.Count;
            if (oldest.HasValue)
                data.OldestSnapshotDays = (int)(DateTime.UtcNow - oldest.Value).TotalDays;
        }
        catch { }
    }

    private static void EnrichVmNics(ManagementScope scope, string vmGuid, VirtVmData data)
    {
        try
        {
            using var s = new ManagementObjectSearcher(scope,
                new ObjectQuery(
                    $"SELECT Address,ElementName FROM Msvm_SyntheticEthernetPortSettingData " +
                    $"WHERE InstanceID LIKE 'Microsoft:{vmGuid}%'"));

            foreach (ManagementObject nic in s.Get())
            {
                string? mac = nic["Address"]?.ToString();
                if (string.IsNullOrEmpty(mac)) continue;

                // Normalise MAC: AABBCCDDEE11 → aa:bb:cc:dd:ee:11
                if (mac.Length == 12)
                    mac = string.Join(":", Enumerable.Range(0, 6)
                        .Select(i => mac.Substring(i * 2, 2))).ToLowerInvariant();

                data.Nics.Add(new VirtNicData
                {
                    MacAddress  = mac,
                    AdapterType = "synthetic",
                    Connected   = true,
                });
            }
        }
        catch { }
    }

    private static void EnrichVmGuestInfo(ManagementScope scope, string vmGuid, VirtVmData data)
    {
        try
        {
            // Msvm_GuestNetworkAdapterConfiguration — populated when Hyper-V Integration Services running
            using var s = new ManagementObjectSearcher(scope,
                new ObjectQuery(
                    $"SELECT IPAddresses,DNSHostname FROM Msvm_GuestNetworkAdapterConfiguration " +
                    $"WHERE InstanceID LIKE 'Microsoft:{vmGuid}%'"));

            string? firstIp = null;
            string? hostname = null;
            foreach (ManagementObject gc in s.Get())
            {
                string[]? ips = gc["IPAddresses"] as string[];
                if (firstIp == null)
                    firstIp = ips?.FirstOrDefault(ip =>
                        System.Net.IPAddress.TryParse(ip, out var parsed) &&
                        !ip.StartsWith("169.254") && !ip.StartsWith("fe80"));

                if (hostname == null)
                    hostname = gc["DNSHostname"]?.ToString();
            }

            if (firstIp != null)  data.GuestIp = firstIp;
            if (hostname != null) data.GuestHostname = hostname;
        }
        catch { }
    }

    // ── Virtual networks (Hyper-V switches) ───────────────────────────────────

    private static List<VirtNetworkData> CollectNetworks(ManagementScope scope)
    {
        var nets = new List<VirtNetworkData>();
        try
        {
            using var s = new ManagementObjectSearcher(scope,
                new ObjectQuery("SELECT Name,ElementName FROM Msvm_VirtualEthernetSwitch"));

            foreach (ManagementObject sw in s.Get())
            {
                string? id   = sw["Name"]?.ToString();
                string? name = sw["ElementName"]?.ToString();
                if (string.IsNullOrEmpty(id)) continue;

                nets.Add(new VirtNetworkData
                {
                    NetworkId = id,
                    Name      = name ?? id,
                    Type      = "hyperv_switch",
                });
            }
        }
        catch { }
        return nets;
    }

    // ── Helper ────────────────────────────────────────────────────────────────

    private static string StateToString(int state) => state switch
    {
        2     => "powered_on",
        3     => "powered_off",
        4     => "stopping",
        6     => "suspended",
        9     => "suspended",
        10    => "starting",
        11    => "powered_off",
        32768 => "powered_on",
        32769 => "powered_off",
        _     => "unknown",
    };
}
