using System.Text.Json;
using LiderCollector.Core;
using LiderCollector.Dlp;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LiderCollector.Tests;

/// <summary>1.7.0: user-group scope, clipboard activity (no content), share transfer detection, verified policy state.</summary>
[Collection("DlpPolicyStatics")]   // DlpPolicy.Live / AppliedHash are process-wide: classes that touch them must not run in parallel
public class Dlp17Tests
{
    private static readonly DateTime T0 = new(2026, 11, 24, 9, 0, 0, DateTimeKind.Utc);
    private static DlpEvent Ev(string type, string? user) => new("uid-" + Guid.NewGuid().ToString("N")[..8], type, T0, "PC01", new Dictionary<string, object?> { ["user"] = user });

    // ───────────────────────── user scope ─────────────────────────

    [Theory]
    [InlineData(@"UCI\Ayse", "ayse", true)]
    [InlineData(@"uci\ayse", @"UCI\AYSE", true)]
    [InlineData("ayse", "ayse", true)]
    [InlineData(@"UCI\ayse", @"OTHER\ayse", false)]   // a member that names a domain must match the domain too
    [InlineData(@"UCI\ayse2", "ayse", false)]          // no prefix matching
    [InlineData("", "ayse", false)]
    public void Accounts_are_matched_like_the_server_does(string actor, string member, bool expected) => Assert.Equal(expected, DlpUserScope.Same(actor, member));

    [Fact]
    public void A_user_scoped_policy_replaces_other_users_and_unattributed_events_with_skip_markers_but_keeps_the_read_position_moving()
    {
        var items = new List<(long, DlpEvent)> { (1, Ev("file_created", @"UCI\ayse")), (2, Ev("file_created", @"UCI\mehmet")), (3, Ev("usb_connected", null)), (4, Ev("skipped", null)), (5, Ev("print_job", "AYSE")) };
        var r = DlpUserScope.Filter(items, new[] { "ayse" }, out int skipped);
        Assert.Equal(2, skipped); Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, r.Select(x => x.Position).ToArray());
        Assert.Equal(new[] { "file_created", "skipped", "skipped", "skipped", "print_job" }, r.Select(x => x.Event.Type).ToArray());
        Assert.All(r.Where(x => x.Position is 2 or 3), x => Assert.Empty(x.Event.Data));   // a skipped marker carries nothing about the event it replaced
        Assert.True(DlpUserScope.Allows(Array.Empty<string>(), null), "no scope = everyone, also unattributed events");
    }

    private sealed class OneShotSource : IDlpSource
    {
        private readonly List<(long, DlpEvent)> _items; public OneShotSource(List<(long, DlpEvent)> items) { _items = items; }
        public string Name => "files"; public bool IsEnabled(DlpConfig cfg) => true; public bool Prepare(DlpConfig cfg, out string? problem) { problem = null; return true; }
        public IReadOnlyList<(long Position, DlpEvent Event)> ReadNew(long after, int max, DlpConfig cfg) => _items.Where(i => i.Item1 > after).ToList();
    }
    private sealed class MemState : IDlpStateStore { public Dictionary<string, long> V = new(); public long Get(string s) => V.TryGetValue(s, out var p) ? p : 0; public void Set(string s, long p) => V[s] = p; }
    private sealed class MemQueue : IQueueSink { public int N; public void Enqueue(string e, object p) => N++; public long Count() => N; }

    [Fact]
    public async Task The_collector_sends_only_the_scoped_users_events_and_still_advances_past_the_others()
    {
        var cfg = new DlpConfig { Enabled = true, OnlyUsers = new() { "ayse" } };
        var sent = new List<DlpEvent>(); var st = new MemState();
        var items = new List<(long, DlpEvent)> { (1, Ev("file_created", @"UCI\ayse")), (2, Ev("file_created", @"UCI\mehmet")) };
        var c = new DlpCollector(cfg, new IDlpSource[] { new OneShotSource(items) }, st, (ev, _) => { sent.AddRange(ev); return Task.FromResult(SendOutcome.Ok); }, new MemQueue(), NullLogger.Instance);
        var r = await c.RunAsync(true, CancellationToken.None);
        Assert.Single(sent); Assert.Equal(@"UCI\ayse", sent[0].Data["user"]); Assert.Equal(1, r.Filtered); Assert.Equal(2L, st.V["files"]);   // the position moved past the filtered event
    }

    // ───────────────────────── policy ─────────────────────────

    [Fact]
    public void A_policy_applies_scope_and_clipboard_and_a_policy_without_scope_clears_the_user_filter()
    {
        var cfg = new DlpConfig();
        var p = JsonSerializer.Deserialize<DlpPolicyDto>("""{"enabled":true,"clipboard":{"enabled":true},"scope":{"only_users":["  Ayse ","UCI\\Mehmet","","ayse"]},"print":{"enabled":true,"document_name":"hash"}}""")!;
        Assert.True(DlpPolicy.Apply(cfg, p));
        Assert.True(cfg.Clipboard.Enabled); Assert.Equal(new[] { "ayse", @"uci\mehmet" }, cfg.OnlyUsers);
        var q = JsonSerializer.Deserialize<DlpPolicyDto>("""{"enabled":true,"print":{"enabled":true,"document_name":"hash"}}""")!;
        Assert.True(DlpPolicy.Apply(cfg, q)); Assert.Empty(cfg.OnlyUsers); Assert.False(cfg.Clipboard.Enabled);
        Assert.False(DlpPolicy.Apply(cfg, q), "an identical policy changes nothing");
        var off = JsonSerializer.Deserialize<DlpPolicyDto>("""{"enabled":false,"clipboard":{"enabled":true}}""")!; DlpPolicy.Apply(cfg, off); Assert.False(cfg.Clipboard.Enabled, "a source cannot be on while the master switch is off");
    }

    [Fact]
    public void The_effective_state_is_reported_with_the_applied_fingerprint_so_the_panel_can_verify_not_just_receive()
    {
        var cfg = new DlpConfig(); DlpPolicy.Apply(cfg, JsonSerializer.Deserialize<DlpPolicyDto>("""{"enabled":true,"usb":{"enabled":true},"clipboard":{"enabled":true},"scope":{"only_users":["a","b"]}}""")!);
        Assert.Equal("on=1,print=0,usb=1,files=0,apps=0,sensitive=0,rdp=0,clipboard=1,users=2", DlpPolicy.EffectiveSummary(cfg));
        DlpPolicy.Live = cfg; DlpPolicy.AppliedHash = "0123456789abcdef";
        try
        {
            var l = DlpPolicy.WithPolicyStatus(null)!; var j = JsonSerializer.Serialize(l);
            Assert.Contains("\"policy\"", j); Assert.Contains("0123456789abcdef", j); Assert.Contains("policy_effective", j); Assert.Contains("clipboard=1", j);
        }
        finally { DlpPolicy.AppliedHash = null; DlpPolicy.Live = null; }
    }

    // ───────────────────────── clipboard ─────────────────────────

    [Fact]
    public void The_clipboard_counter_difference_handles_wrap_around_and_the_first_look_and_is_capped()
    {
        Assert.Equal(0, ClipboardSampler.Delta(null, 500)); Assert.Equal(3, ClipboardSampler.Delta(10, 13)); Assert.Equal(0, ClipboardSampler.Delta(13, 13));
        Assert.Equal(2, ClipboardSampler.Delta(uint.MaxValue - 1, 0)); Assert.Equal(1000, ClipboardSampler.Delta(0, 5_000_000));
    }

    private static ClipboardSample Cs(int sec, int changes, string kind = "text", string? owner = "notepad.exe", string? user = @"UCI\ayse", int session = 2) => new(T0.AddSeconds(sec), session, user, owner, changes, new[] { kind });

    [Fact]
    public void Clipboard_changes_are_summed_per_user_application_and_window_into_one_event_with_counts_only()
    {
        var a = new ClipboardAggregator(60);
        Assert.Empty(a.Add(Cs(0, 2))); Assert.Empty(a.Add(Cs(10, 3, "files"))); Assert.Empty(a.Add(Cs(20, 1, "image")));
        Assert.Empty(a.Add(Cs(25, 4, "text", "chrome.exe")));                       // another application: its own window
        var done = a.Add(Cs(65, 1));                                                  // the first window is over
        var w = Assert.Single(done); Assert.Equal(6, w.Changes); Assert.Equal((2, 3, 1, 0), (w.Text, w.Files, w.Image, w.Other)); Assert.Equal("notepad.exe", w.Owner);
        Assert.Single(a.Flush(T0.AddSeconds(200)).Where(x => x.Owner == "chrome.exe"));
        Assert.Empty(a.Add(Cs(0, 0))); Assert.Empty(a.Add(Cs(0, 5, user: null)));   // no change / no user: nothing is kept
    }

    [Fact]
    public void The_clipboard_source_emits_activity_events_without_any_content_field_and_marks_rdp_clipboard_redirection()
    {
        var buf = new ClipboardBuffer(); var now = T0.AddMinutes(10); var src = new ClipboardSource(buf, () => now, "PC01");
        buf.Add(Cs(0, 2, "text", "WINWORD.EXE")); buf.Add(Cs(5, 1, "files", "rdpclip.exe", @"UCI\ali", 3));
        var cfg = new DlpConfig { Enabled = true }; cfg.Clipboard.Enabled = true;
        var r = src.ReadNew(0, 50, cfg);
        Assert.Equal(2, r.Count); Assert.All(r, x => Assert.Equal("clipboard_activity", x.Event.Type));
        var word = r.First(x => (string?)x.Event.Data["app"] == "WINWORD").Event.Data; Assert.Equal(2L, word["changes"]); Assert.Equal(2L, word["text"]); Assert.Equal("local", word["via"]);
        var rdp = r.First(x => (string?)x.Event.Data["app"] == "rdpclip").Event.Data; Assert.Equal("rdp_clipboard", rdp["via"]); Assert.Equal(1L, rdp["files"]);
        var keys = r.SelectMany(x => x.Event.Data.Keys).Distinct().ToHashSet();
        Assert.Subset(new HashSet<string> { "user", "session_id", "process", "app", "changes", "text", "files", "image", "other", "start", "end", "via" }, keys);   // counts and names only: nothing else can leak
        Assert.Empty(src.ReadNew(r.Max(x => x.Position), 50, cfg));                                                                                               // nothing is sent twice
        Assert.False(src.IsEnabled(new DlpConfig { Enabled = true }), "off unless the policy switches it on");
    }

    [Fact]
    public void The_helper_line_stays_compatible_in_both_directions_and_the_service_keeps_only_known_format_kinds()
    {
        var old = JsonSerializer.Deserialize<AppSampleWire>("""{"T":"2026-11-24T09:00:00Z","P":"a.exe","W":null,"I":3,"L":false}""")!;
        Assert.Equal(0, old.CC); Assert.Null(old.CO);                                                                    // a 1.6 helper sends no clipboard fields
        var newer = JsonSerializer.Deserialize<AppSampleWire>("""{"T":"2026-11-24T09:00:00Z","P":"a.exe","W":null,"I":3,"L":false,"CC":2,"CO":"x\u0001.exe","CK":"text, secret ,files","UNKNOWN":"ignored"}""")!;
        var s = AppUsagePipeServer.Parse(newer, 2, @"UCI\ayse"); var c = AppUsagePipeServer.ParseClipboard(newer, s);
        Assert.Equal(new[] { "text", "files" }, c.Kinds); Assert.Equal("x.exe", c.Owner); Assert.Equal(2, c.Changes);
    }

    // ───────────────────────── share transfer ─────────────────────────

    private sealed class ShareEnv : IFileEnvironment
    {
        public List<RawFileEvent> Raw = new(); public Dictionary<string, FileStamp> Stats = new(StringComparer.OrdinalIgnoreCase); public List<string> Watched = new();
        public void Watch(IReadOnlyCollection<string> roots) { Watched = roots.ToList(); }
        public IReadOnlyList<RawFileEvent> Drain(int max) { var r = Raw.Take(max).ToList(); Raw.RemoveRange(0, r.Count); return r; }
        public IReadOnlyDictionary<string, FileStamp> Scan(string root, int max) => new Dictionary<string, FileStamp>();
        public FileStamp? Stat(string path) => Stats.TryGetValue(path, out var s) ? s : null;
        public string? Owner(string path) => @"UCI\ayse"; public string? SessionUser() => @"uci\ayse";
        public string RootKind(string path) => path.StartsWith(@"\\") || path.StartsWith("Z:", StringComparison.OrdinalIgnoreCase) ? "network" : path.StartsWith("E:", StringComparison.OrdinalIgnoreCase) ? "removable" : "local";
    }

    private static DlpConfig ShareCfg() { var c = new DlpConfig { Enabled = true }; c.Files.Enabled = true; c.Files.Paths.AddRange(new[] { @"C:\Work", @"\\srv\docs" }); return c; }

    private static (FileActivitySource Src, ShareEnv Env, FileIndex Idx, Func<DateTime> Now, Action<int> Advance) Setup()
    {
        var env = new ShareEnv(); var idx = new FileIndex(); var now = T0; var src = new FileActivitySource(env, idx, () => now, "PC01");
        idx.Set(@"C:\Work\Plan.docx", new FileStamp(2048, T0.AddHours(-1)), T0.AddMinutes(-30));
        return (src, env, idx, () => now, s => now = now.AddSeconds(s));
    }

    [Fact]
    public void A_file_that_appears_on_a_share_with_the_same_name_size_and_time_as_a_watched_local_file_is_a_transfer_to_the_share()
    {
        var (src, env, _, _, adv) = Setup(); var dest = @"\\srv\docs\Plan.docx"; var cfg = ShareCfg();
        env.Raw.Add(new RawFileEvent(RawFileKind.Created, dest, null, T0, @"\\srv\docs", new FileStamp(10, T0), false));                   // the copy has just started: only a little is there
        var first = src.ReadNew(0, 50, cfg); Assert.Equal(new[] { "file_created" }, first.Select(x => x.Event.Type).ToArray());
        Assert.Equal("srv", first[0].Event.Data["share"]);
        env.Stats[dest] = new FileStamp(2048, T0.AddHours(-1)); adv(2);
        Assert.DoesNotContain(src.ReadNew(first.Max(x => x.Position), 50, cfg), x => x.Event.Type == "file_copied_to_share");   // still inside the quiet period
        adv(10);
        var done = src.ReadNew(first.Max(x => x.Position), 50, cfg); var e = Assert.Single(done, x => x.Event.Type == "file_copied_to_share").Event;
        Assert.Equal("name_size_time", e.Data["confidence"]); Assert.Equal("copy", e.Data["transfer"]); Assert.Equal("smb", e.Data["via"]); Assert.Equal("srv", e.Data["share"]);
        Assert.Equal(@"C:\Work\Plan.docx", e.Data["source_path"]); Assert.Equal("local", e.Data["source_kind"]); Assert.Equal(2048L, e.Data["size_bytes"]); Assert.Equal(@"UCI\ayse", e.Data["user"]);
        Assert.Empty(src.ReadNew(done.Max(x => x.Position), 50, cfg));   // reported once
    }

    [Fact]
    public void Without_a_matching_source_nothing_is_claimed_a_different_size_a_share_to_share_copy_and_an_unreadable_file_are_ordinary_events()
    {
        var (src, env, idx, _, adv) = Setup(); var cfg = ShareCfg();
        string d1 = @"\\srv\docs\Plan.docx", d2 = @"\\srv\docs\Other.docx", d3 = @"\\srv\docs\Gone.docx";
        idx.Set(@"\\srv\docs\Other.docx.bak", new FileStamp(5, T0), T0); idx.Set(@"Z:\Shared\Other.docx", new FileStamp(500, T0), T0);   // a copy that lives on a share is not a source
        env.Stats[d1] = new FileStamp(999, T0); env.Stats[d2] = new FileStamp(500, T0);
        foreach (var d in new[] { d1, d2, d3 }) env.Raw.Add(new RawFileEvent(RawFileKind.Created, d, null, T0, @"\\srv\docs", new FileStamp(1, T0), false));
        src.ReadNew(0, 50, cfg); adv(30);
        Assert.DoesNotContain(src.ReadNew(0, 50, cfg), x => x.Event.Type == "file_copied_to_share");
    }

    [Fact]
    public void A_name_and_size_match_without_the_same_time_is_reported_with_the_weaker_confidence()
    {
        var (src, env, _, _, adv) = Setup(); var dest = @"\\srv\docs\Plan.docx"; var cfg = ShareCfg();
        env.Raw.Add(new RawFileEvent(RawFileKind.Created, dest, null, T0, @"\\srv\docs", new FileStamp(1, T0), false)); src.ReadNew(0, 50, cfg);
        env.Stats[dest] = new FileStamp(2048, T0.AddDays(2)); adv(20);
        var e = Assert.Single(src.ReadNew(0, 50, cfg), x => x.Event.Type == "file_copied_to_share").Event; Assert.Equal("name_size", e.Data["confidence"]);
    }

    [Fact]
    public void A_move_from_a_computer_folder_into_a_share_is_a_certain_transfer_and_a_tsclient_share_is_the_rdp_drive_redirection()
    {
        var (src, env, _, _, _) = Setup(); var cfg = ShareCfg(); cfg.Files.Paths.Add(@"\\tsclient\C");
        string dest = @"\\tsclient\C\Plan.docx";
        env.Stats[dest] = new FileStamp(2048, T0); env.Raw.Add(new RawFileEvent(RawFileKind.Renamed, dest, @"C:\Work\Plan.docx", T0, @"\\tsclient\C", new FileStamp(2048, T0), false));
        var e = Assert.Single(src.ReadNew(0, 50, cfg), x => x.Event.Type == "file_copied_to_share").Event;
        Assert.Equal("path", e.Data["confidence"]); Assert.Equal("move", e.Data["transfer"]); Assert.Equal("rdp_drive", e.Data["via"]); Assert.Equal("tsclient", e.Data["share"]);
    }

    [Fact]
    public void Share_roots_and_hosts_are_read_from_unc_paths_only()
    {
        Assert.Equal(@"\\srv\docs\", FileActivitySource.ShareRoot(@"\\srv\docs\a\b.txt")); Assert.Equal("srv", FileActivitySource.ShareHost(@"\\SRV\docs\a")); Assert.Null(FileActivitySource.ShareHost(@"Z:\a"));
        Assert.Equal(@"Z:\", FileActivitySource.ShareRoot(@"Z:\a\b.txt"));
    }
}
