using LiderCollector.Modules.Virtualization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LiderCollector.Tests;

/// <summary>Hyper-V live usage and snapshot sizes: the calculations (fixtures) and the real host-level read on this machine.</summary>
public class HyperVUsageTests
{
    private static readonly (string, double)[] Vps =
    {
        ("web01:Hv VP 0", 40), ("web01:Hv VP 1", 20), ("web010:Hv VP 0", 99), ("Root VP 0", 7), ("web01:Hv VP x", 100), ("db01:Hv VP 0", 0), ("_Total", 12),
    };

    [Fact]
    public void A_vm_load_is_the_average_of_its_own_virtual_processors_only()
    {
        Assert.Equal(30.0, HyperVUsage.VmCpuPercent(Vps, "web01"));         // not web010, not the root partition, not a malformed instance name
        Assert.Equal(0.0, HyperVUsage.VmCpuPercent(Vps, "db01"));           // a real zero is a real answer
        Assert.Null(HyperVUsage.VmCpuPercent(Vps, "stopped-vm"));           // no counter instance: unknown, not 0
        Assert.Equal(100.0, HyperVUsage.VmCpuPercent(new[] { ("a:Hv VP 0", 250.0) }, "a"));   // clamped to the valid range
        Assert.Equal(30.0, HyperVUsage.VmCpuPercent(new[] { ("WEB01:hv vp 0", 30.0) }, "web01"));   // counter names are not case sensitive
    }

    [Fact]
    public void Mhz_figures_come_from_the_load_and_the_clock_and_are_null_when_either_is_unknown()
    {
        Assert.Equal(1440L, HyperVUsage.VmCpuMhz(30.0, 2, 2400));            // 30 % of 2 x 2400 MHz
        Assert.Null(HyperVUsage.VmCpuMhz(null, 2, 2400)); Assert.Null(HyperVUsage.VmCpuMhz(30.0, 0, 2400)); Assert.Null(HyperVUsage.VmCpuMhz(30.0, 2, 0)); Assert.Null(HyperVUsage.VmCpuMhz(30.0, null, 2400));
        Assert.Equal(9600L, HyperVUsage.HostCpuMhz(25.0, 38400)); Assert.Equal(38400L, HyperVUsage.HostCpuMhz(180.0, 38400)); Assert.Null(HyperVUsage.HostCpuMhz(null, 38400)); Assert.Null(HyperVUsage.HostCpuMhz(25, null));
        Assert.Equal(64.0, HyperVUsage.HostRamUsedGb(134217728, 67108864));   // 128 GB visible, 64 GB free
        Assert.Null(HyperVUsage.HostRamUsedGb(0, 0)); Assert.Null(HyperVUsage.HostRamUsedGb(1000, 2000)); Assert.Null(HyperVUsage.HostRamUsedGb(null, 5)); Assert.Null(HyperVUsage.HostRamUsedGb(1000, null));
    }

    [Fact]
    public void A_snapshot_size_counts_only_its_differencing_disks_and_a_base_disk_is_never_attributed_to_it()
    {
        long Size(string p) => p switch { @"D:\VM\web01\web01_A1.avhdx" => 5L * 1_073_741_824, @"D:\VM\web01\web01_A2.AVHD" => 1_073_741_824, @"D:\VM\web01\web01.vhdx" => 100L * 1_073_741_824, _ => -1 };
        Assert.Equal(6.0, HyperVUsage.SnapshotDeltaGb(new[] { @"D:\VM\web01\web01_A1.avhdx", @"D:\VM\web01\web01_A2.AVHD", @"D:\VM\web01\web01.vhdx" }, p => Size(p) < 0 ? null : Size(p)));
        Assert.Null(HyperVUsage.SnapshotDeltaGb(new[] { @"D:\VM\web01\web01.vhdx" }, p => Size(p)));           // base disk only: nothing to report
        Assert.Null(HyperVUsage.SnapshotDeltaGb(new[] { @"D:\VM\web01\missing.avhdx", null, " " }, _ => null)); // unreadable / empty: unknown, not 0
        Assert.Null(HyperVUsage.SnapshotDeltaGb(Array.Empty<string?>(), _ => 1));
    }

    [Fact]
    public void Integration_services_uptime_and_replica_are_unknown_unless_really_read()
    {
        Assert.Equal("ok", HyperVUsage.IntegrationServicesState(true, new[] { 2 }));
        Assert.Equal("lostcommunication", HyperVUsage.IntegrationServicesState(true, new[] { 13 }));
        Assert.Equal("nocontact", HyperVUsage.IntegrationServicesState(true, new[] { 12 }));
        Assert.Equal("error", HyperVUsage.IntegrationServicesState(true, new[] { 6 }));
        Assert.Null(HyperVUsage.IntegrationServicesState(false, new[] { 2 }));     // a stopped VM has no services state
        Assert.Null(HyperVUsage.IntegrationServicesState(true, Array.Empty<int>())); Assert.Null(HyperVUsage.IntegrationServicesState(true, null));
        Assert.Equal(3600L, HyperVUsage.UptimeSeconds(true, 3_600_000)); Assert.Null(HyperVUsage.UptimeSeconds(false, 3_600_000)); Assert.Null(HyperVUsage.UptimeSeconds(true, null)); Assert.Null(HyperVUsage.UptimeSeconds(true, -5));
        Assert.Null(HyperVUsage.Replication(0, 1)); Assert.Null(HyperVUsage.Replication(null, 3));                   // replication not configured: no replica status at all
        Assert.Equal(("replicating", "normal"), HyperVUsage.Replication(3, 1));
        Assert.Equal(("critical", "critical"), HyperVUsage.Replication(8, 3));
        Assert.Equal(("suspended", "critical"), HyperVUsage.Replication(7, null));   // suspended without a health value is still a problem
        Assert.Equal(("replicating", "unknown"), HyperVUsage.Replication(3, null));
    }

    [Fact]
    public async Task On_a_real_hyper_v_host_the_host_usage_is_plausible_or_honestly_empty()
    {
        var m = new HyperVModule(NullLogger<HyperVModule>.Instance);
        if (!m.IsAvailable()) return;                                        // no Hyper-V WMI namespace on this computer: nothing to measure
        var payload = await m.RunAsync(CancellationToken.None) as VirtSyncPayload; Assert.NotNull(payload);
        var h = Assert.Single(payload!.Hosts);
        if (h.RamUsageGb is { } ram) { Assert.InRange(ram, 0.1, h.RamTotalGb ?? 4096); }
        if (h.CpuUsageMhz is { } cpu) { Assert.InRange(cpu, 0, h.CpuTotalMhz ?? long.MaxValue); }
        foreach (var vm in payload.VMs.Where(v => v.PowerState != "poweredOn")) { Assert.Null(vm.CpuUsageMhz); Assert.Null(vm.RamUsageMb); }   // a stopped VM has no usage
    }

    private const string VhdXml = "<INSTANCE CLASSNAME=\"Msvm_VirtualHardDiskSettingData\"><PROPERTY NAME=\"Type\" TYPE=\"uint16\"><VALUE>3</VALUE></PROPERTY>"
        + "<PROPERTY NAME=\"MaxInternalSize\" TYPE=\"uint64\"><VALUE>107374182400</VALUE></PROPERTY><PROPERTY NAME=\"ParentPath\" TYPE=\"string\"><VALUE>D:\\base.vhdx</VALUE></PROPERTY></INSTANCE>";

    [Fact]
    public void A_vhd_setting_document_gives_capacity_type_and_parent_and_garbage_gives_nothing()
    {
        var (max, type, parent) = HyperVUsage.ParseVhdSetting(VhdXml);
        Assert.Equal(107374182400L, max); Assert.Equal(3, type); Assert.Equal("D:\\base.vhdx", parent);
        Assert.Equal((null, null, null), HyperVUsage.ParseVhdSetting("<not xml"));
        Assert.Equal((null, null, null), HyperVUsage.ParseVhdSetting(null));
        Assert.Null(HyperVUsage.ParseVhdSetting(VhdXml.Replace("107374182400", "0")).MaxBytes);          // a zero capacity is not a capacity
        Assert.Null(HyperVUsage.ParseVhdSetting(VhdXml.Replace("107374182400", "-5")).MaxBytes);
    }

    [Fact]
    public void Disk_sizes_separate_the_allocated_capacity_from_the_real_file_and_never_invent_a_number()
    {
        Assert.Equal((100.0, 12.5, true), HyperVUsage.DiskSizes(107374182400L, 13421772800L));          // dynamic disk: 100 GB for the guest, 12.5 GB on the host
        Assert.Equal((100.0, 100.0, false), HyperVUsage.DiskSizes(107374182400L, 107374182400L));       // fixed disk
        Assert.Equal((null, 5.0, false), HyperVUsage.DiskSizes(null, 5368709120L));                      // capacity unknown: size stays null, thin is not guessed
        Assert.Equal((100.0, null, false), HyperVUsage.DiskSizes(107374182400L, null));                  // file unreadable
        Assert.Equal((null, null, false), HyperVUsage.DiskSizes(0, -1));
    }

    private static readonly (string, long?, long?)[] Vols =
    {
        ("C:\\", 500_000_000_000L, 100_000_000_000L), ("D:\\", 2_000_000_000_000L, 1_500_000_000_000L), ("C:\\ClusterStorage\\Volume1\\", 4_000_000_000_000L, 1_000_000_000_000L),
    };

    [Fact]
    public void A_disk_belongs_to_the_volume_with_the_longest_matching_mount_point()
    {
        Assert.Equal("D:\\", HyperVUsage.VolumeFor("d:\\VMs\\web\\disk.vhdx", Vols)?.Name);              // not case sensitive
        Assert.Equal("C:\\ClusterStorage\\Volume1\\", HyperVUsage.VolumeFor("C:\\ClusterStorage\\Volume1\\web\\disk.vhdx", Vols)?.Name);   // the CSV, not C:
        Assert.Equal("C:\\", HyperVUsage.VolumeFor("C:\\ClusterStorageX\\disk.vhdx", Vols)?.Name);       // a look-alike folder name is not the mount point
        Assert.Null(HyperVUsage.VolumeFor("E:\\disk.vhdx", Vols));
        Assert.Null(HyperVUsage.VolumeFor("", Vols)); Assert.Null(HyperVUsage.VolumeFor(null, Vols));
        Assert.Equal("CSV", HyperVUsage.VolumeKind("C:\\ClusterStorage\\Volume1\\")); Assert.Equal("local", HyperVUsage.VolumeKind("D:\\"));
    }

    [Fact]
    public void Datastores_are_the_volumes_that_really_hold_vm_disks_with_the_number_of_vms_using_them()
    {
        VirtVmData Vm(string id, params string?[] stores) { var v = new VirtVmData { VmUuid = id, Name = id }; foreach (var s in stores) v.Disks.Add(new VirtDiskData { DatastoreId = s }); return v; }
        var ds = HyperVUsage.Datastores(new[] { Vm("a", "D:\\", "D:\\"), Vm("b", "D:\\", "C:\\ClusterStorage\\Volume1\\"), Vm("c", (string?)null) }, Vols);
        Assert.Equal(2, ds.Count);                                                                        // C: holds no VM disk and is not listed
        var d = ds.Single(x => x.DatastoreId == "D:\\");
        Assert.Equal(2, d.VmCount);                                                                       // VM a (two disks) counts once, plus VM b
        Assert.Equal(1862.65, d.CapacityGb); Assert.Equal(1396.98, d.FreeGb); Assert.Equal("local", d.Type); Assert.Equal("D:", d.Name);
        var c = ds.Single(x => x.Type == "CSV"); Assert.Equal(1, c.VmCount);
        var unknown = HyperVUsage.Datastores(new[] { Vm("a", "Z:\\") }, Vols).Single();                  // a volume Windows did not list: present, capacity unknown, not 0
        Assert.Null(unknown.CapacityGb); Assert.Null(unknown.FreeGb);
        Assert.Equal("up", HyperVUsage.ClusterNodeState(0)); Assert.Equal("paused", HyperVUsage.ClusterNodeState(2)); Assert.Equal("unknown", HyperVUsage.ClusterNodeState(null)); Assert.Equal("unknown", HyperVUsage.ClusterNodeState(9));
    }
}
