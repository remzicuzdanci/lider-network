using System.Diagnostics;
using System.Text.Json;
using LiderCollector.Core;
using LiderCollector.Dlp;
using Xunit;

namespace LiderCollector.Tests;

/// <summary>1.7.0 against older and newer peers: old servers and old on-disk state in, new server whitelist out, and a resource budget for the new code paths.</summary>
public sealed class Dlp17CompatTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lc-17-" + Guid.NewGuid().ToString("N"));
    public Dlp17CompatTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private static readonly DateTime T0 = new(2026, 11, 24, 9, 0, 0, DateTimeKind.Utc);

    // ───────────────────── older peers ─────────────────────

    [Fact]
    public void A_policy_from_a_1_5_server_without_any_1_6_or_1_7_block_applies_and_leaves_the_new_sources_off()
    {
        var p = JsonSerializer.Deserialize<DlpPolicyDto>("""{"enabled":true,"print":{"enabled":true,"document_name":"hash"},"usb":{"enabled":true,"file_events":true,"mode":"monitor"},"files":{"enabled":true,"paths":["C:\\Work"],"path_mode":"folder"},"app_usage":{"enabled":true,"title_mode":"none"}}""")!;
        var cfg = new DlpConfig(); Assert.True(DlpPolicy.Apply(cfg, p));
        Assert.True(cfg.Print.Enabled && cfg.Usb.Enabled && cfg.Files.Enabled && cfg.AppUsage.Enabled); Assert.Equal("folder", cfg.Files.PathMode);
        Assert.False(cfg.Clipboard.Enabled); Assert.False(cfg.Rdp.Enabled); Assert.False(cfg.Sensitive.Enabled); Assert.Empty(cfg.OnlyUsers);
        Assert.Equal("on=1,print=1,usb=1,files=1,apps=1,sensitive=0,rdp=0,clipboard=0,users=0", DlpPolicy.EffectiveSummary(cfg));
    }

    [Fact]
    public void The_policy_file_and_read_positions_written_by_1_5_0_load_unchanged()
    {
        File.WriteAllText(Path.Combine(_dir, "dlp-policy.json"), """{"enabled":true,"print":{"enabled":true,"document_name":"hash"},"files":{"enabled":true,"paths":["C:\\Work"],"path_mode":"full"}}""");
        var saved = DlpPolicy.Load(_dir); Assert.NotNull(saved); var cfg = new DlpConfig(); DlpPolicy.Apply(cfg, saved); Assert.True(cfg.Enabled && cfg.Files.Enabled);
        File.WriteAllText(Path.Combine(_dir, "dlp-state.json"), """{"print":123,"usb":4,"files":99,"apps":7}""");
        var st = new FileDlpState(_dir); Assert.Equal(99L, st.Get("files")); Assert.Equal(123L, st.Get("print")); Assert.Equal(0L, st.Get("clipboard"));   // a source that did not exist starts at zero
        st.Set("clipboard", 5); var again = new FileDlpState(_dir); Assert.Equal((99L, 5L), (again.Get("files"), again.Get("clipboard")));
    }

    [Fact]
    public void A_1_5_0_collector_json_keeps_the_identity_and_dlp_settings_and_the_new_sources_default_to_off()
    {
        var path = Path.Combine(_dir, "collector.json");
        File.WriteAllText(path, """{ "server_url": "https://liderone.uci.local", "collector_id": 14, "enrolled_bios_uuid": "AAAA1111-2222-3333-4444-555566667777", "update_channel": "pilot", "dlp": { "enabled": true, "files": { "enabled": true, "paths": ["C:\\PilotTest"] }, "app_usage": { "enabled": true } } }""");
        var before = File.ReadAllBytes(path);
        var c = CollectorConfig.Load(path);
        Assert.True(c.IsEnrolled); Assert.Equal(14, c.CollectorId); Assert.Equal("https://liderone.uci.local", c.ServerUrl); Assert.Equal("AAAA1111-2222-3333-4444-555566667777", c.EnrolledBiosUuid); Assert.Equal("pilot", c.UpdateChannel);
        Assert.True(c.Dlp.Enabled && c.Dlp.Files.Enabled && c.Dlp.AppUsage.Enabled); Assert.Equal(new[] { @"C:\PilotTest" }, c.Dlp.Files.Paths);
        Assert.False(c.Dlp.Clipboard.Enabled); Assert.Empty(c.Dlp.OnlyUsers); Assert.False(c.Dlp.Rdp.Enabled);
        Assert.Equal(before, File.ReadAllBytes(path));   // loading never rewrites the file
    }

    // ───────────────────── newer server whitelist ─────────────────────

    private sealed class Env : IFileEnvironment
    {
        public List<RawFileEvent> Raw = new(); public Dictionary<string, FileStamp> Stats = new(StringComparer.OrdinalIgnoreCase);
        public void Watch(IReadOnlyCollection<string> roots) { }
        public IReadOnlyList<RawFileEvent> Drain(int max) { var r = Raw.Take(max).ToList(); Raw.RemoveRange(0, r.Count); return r; }
        public IReadOnlyDictionary<string, FileStamp> Scan(string root, int max) => new Dictionary<string, FileStamp>();
        public FileStamp? Stat(string path) => Stats.TryGetValue(path, out var s) ? s : null;
        public string? Owner(string path) => @"UCI\ayse"; public string? SessionUser() => @"uci\ayse";
        public string RootKind(string path) => path.StartsWith(@"\\") ? "network" : "local";
    }

    [Fact]
    public void Every_field_of_the_new_event_types_is_accepted_by_the_server_whitelist()
    {
        var php = DlpServerContractTests.ServerSource(); if (php is null) { Assert.False(Environment.GetEnvironmentVariable("LIDER_REQUIRE_SERVER_CONTRACT") == "1", "server source not found but required"); return; }
        var wl = DlpServerContractTests.Whitelist(php); Assert.True(wl.ContainsKey("file_copied_to_share") && wl.ContainsKey("clipboard_activity"), "the server does not know the 1.7 event types: " + string.Join(",", wl.Keys));
        var all = new List<DlpEvent>();
        var cfg = new DlpConfig { Enabled = true }; cfg.Files.Enabled = true; cfg.Files.Paths.AddRange(new[] { @"C:\Work", @"\\srv\docs" }); cfg.Clipboard.Enabled = true;
        var env = new Env(); var idx = new FileIndex(); var now = T0; var src = new FileActivitySource(env, idx, () => now, "PC01");
        idx.Set(@"C:\Work\Plan.docx", new FileStamp(2048, T0.AddHours(-1)), T0.AddMinutes(-30)); var dest = @"\\srv\docs\Plan.docx";
        env.Raw.Add(new RawFileEvent(RawFileKind.Created, dest, null, T0, @"\\srv\docs", new FileStamp(1, T0), false)); all.AddRange(src.ReadNew(0, 50, cfg).Select(x => x.Event));
        env.Stats[dest] = new FileStamp(2048, T0.AddHours(-1)); now = T0.AddSeconds(30); all.AddRange(src.ReadNew(0, 50, cfg).Select(x => x.Event));
        env.Stats[@"\\tsclient\C\m.docx"] = new FileStamp(10, T0); env.Raw.Add(new RawFileEvent(RawFileKind.Renamed, @"\\tsclient\C\m.docx", @"C:\Work\m.docx", T0, @"\\tsclient\C", new FileStamp(10, T0), false)); all.AddRange(src.ReadNew(0, 50, cfg).Select(x => x.Event));
        var buf = new ClipboardBuffer(); buf.Add(new ClipboardSample(T0, 2, @"UCI\ayse", "rdpclip.exe", 2, new[] { "text", "files" })); all.AddRange(new ClipboardSource(buf, () => T0.AddHours(1), "PC01").ReadNew(0, 10, cfg).Select(x => x.Event));
        Assert.Contains(all, e => e.Type == "file_copied_to_share"); Assert.Contains(all, e => e.Type == "clipboard_activity"); Assert.Contains(all, e => e.Type == "file_created" && e.Data.ContainsKey("share"));
        foreach (var e in all)
        {
            Assert.True(wl.ContainsKey(e.Type), "the server does not know the type " + e.Type);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(e.ToWire()));
            foreach (var p in doc.RootElement.GetProperty("data").EnumerateObject()) Assert.True(wl[e.Type].Contains(p.Name), $"{e.Type}.{p.Name} is not in the server whitelist (it would be dropped silently)");
        }
    }

    // ───────────────────── resource budget ─────────────────────

    [Fact]
    public void The_new_code_paths_stay_cheap_with_a_full_index_many_pending_copies_and_a_flood_of_clipboard_samples()
    {
        var idx = new FileIndex(50000); for (int i = 0; i < 50000; i++) idx.Set($@"C:\Work\d{i % 500}\f{i}.txt", new FileStamp(100 + i % 900, T0.AddMinutes(-i % 600)), T0.AddMinutes(-5));
        var sw = Stopwatch.StartNew(); int hits = 0;
        for (int i = 0; i < 200; i++) if (idx.FindCopyEx($"f{i * 7}.txt", new FileStamp(100 + (i * 7) % 900, T0.AddMinutes(-(i * 7) % 600)), @"\\srv\docs\", T0.AddHours(-24), p => !p.StartsWith(@"\\")) is not null) hits++;
        sw.Stop(); Assert.True(sw.ElapsedMilliseconds < 4000, $"200 share lookups over a 50 000-file index took {sw.ElapsedMilliseconds} ms"); Assert.True(hits > 0);

        var agg = new ClipboardAggregator(60); sw.Restart(); int windows = 0;
        for (int i = 0; i < 200_000; i++) windows += agg.Add(new ClipboardSample(T0.AddMilliseconds(i * 20), 2, "UCI\\u" + (i % 50), "app" + (i % 20) + ".exe", 1 + i % 3, new[] { "text" })).Count;
        windows += agg.Flush(T0.AddDays(1)).Count; sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 4000, $"200 000 clipboard samples took {sw.ElapsedMilliseconds} ms"); Assert.True(windows > 0);

        var items = Enumerable.Range(1, 5000).Select(i => ((long)i, new DlpEvent("uid-" + i, "file_created", T0, "PC", new Dictionary<string, object?> { ["user"] = i % 2 == 0 ? @"UCI\ayse" : @"UCI\other" }))).ToList();
        sw.Restart(); var r = DlpUserScope.Filter(items, Enumerable.Range(0, 200).Select(i => "user" + i).Append("ayse").ToList(), out int skipped); sw.Stop();
        Assert.Equal(2500, skipped); Assert.True(sw.ElapsedMilliseconds < 2000, $"filtering 5000 events against 201 accounts took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void The_buffers_are_bounded_so_a_stuck_service_cannot_grow_memory_without_limit()
    {
        var b = new ClipboardBuffer(); for (int i = 0; i < 20_000; i++) b.Add(new ClipboardSample(T0, 2, "u", "a.exe", 1, new[] { "text" }));
        Assert.Equal(5000, b.Drain(100_000).Count);
        var idx = new FileIndex(100); for (int i = 0; i < 5000; i++) idx.Set("C:\\x\\" + i, new FileStamp(1, T0), T0); Assert.True(idx.Count <= 100);
    }
}
