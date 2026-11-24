using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace LiderCollector.Dlp;

/// <summary>
/// One look at the clipboard from the user's session: how many times it changed since the previous look, which kinds of data are on it now, and which application owns it.
/// PRIVACY: the clipboard is never opened. Only its change counter, the list of AVAILABLE format kinds and the owner window's process name are read; the text, files and images on it
/// are not read, measured or sent.
/// </summary>
public sealed record ClipboardSample(DateTime AtUtc, int SessionId, string? User, string? Owner, int Changes, IReadOnlyList<string> Kinds);

/// <summary>Reads the clipboard's change counter, available format kinds and owner process. Content is never touched (no OpenClipboard / GetClipboardData).</summary>
public static class ClipboardSampler
{
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    private const uint CF_TEXT = 1, CF_BITMAP = 2, CF_DIB = 8, CF_UNICODETEXT = 13, CF_HDROP = 15, CF_DIBV5 = 17;

    /// <summary>The current change counter (a number that goes up with every change; wraps around, so only differences are used).</summary>
    public static uint Sequence() => GetClipboardSequenceNumber();

    /// <summary>text | files | image (and "other" when the clipboard holds something else): what KIND of data is on the clipboard, never what it is.</summary>
    public static IReadOnlyList<string> Kinds()
    {
        var k = new List<string>();
        try
        {
            if (IsClipboardFormatAvailable(CF_UNICODETEXT) || IsClipboardFormatAvailable(CF_TEXT)) k.Add("text");
            if (IsClipboardFormatAvailable(CF_HDROP)) k.Add("files");
            if (IsClipboardFormatAvailable(CF_BITMAP) || IsClipboardFormatAvailable(CF_DIB) || IsClipboardFormatAvailable(CF_DIBV5)) k.Add("image");
            if (k.Count == 0) k.Add("other");
        }
        catch { k.Add("other"); }
        return k;
    }

    public static string? Owner() { try { var h = GetClipboardOwner(); return h == IntPtr.Zero ? null : ForegroundSampler.ProcessNameOf(h); } catch { return null; } }

    /// <summary>Counter difference with wrap-around handled; 0 on the first look (nothing to compare with). Capped so a runaway program cannot flood the pipe.</summary>
    public static int Delta(uint? previous, uint now) => previous is null ? 0 : (int)Math.Min(unchecked(now - previous.Value), 1000u);
}

/// <summary>A window of clipboard activity by one user in one application: how many changes of which kind. Counts only.</summary>
public sealed record ClipboardWindow(DateTime StartUtc, DateTime EndUtc, string User, int SessionId, string? Owner, int Changes, int Text, int Files, int Image, int Other);

/// <summary>
/// Sums clipboard samples per (user, session, owner application) over a window, so that a burst of copying is one event, not hundreds. Pure: no clock, no Windows.
/// A window is closed when its length is reached or when the samples stop (<see cref="Flush"/>).
/// </summary>
public sealed class ClipboardAggregator
{
    private sealed class Open { public DateTime Start, Last; public string User = ""; public int Session; public string? Owner; public int Changes, Text, Files, Image, Other; }
    private readonly Dictionary<string, Open> _open = new(); private readonly int _window;
    public ClipboardAggregator(int windowSeconds) { _window = Math.Clamp(windowSeconds, 30, 600); }

    public List<ClipboardWindow> Add(ClipboardSample s)
    {
        var done = new List<ClipboardWindow>();
        if (string.IsNullOrWhiteSpace(s.User) || s.Changes <= 0) return done;
        string key = s.User!.ToLowerInvariant() + "|" + s.SessionId + "|" + (s.Owner ?? "").ToLowerInvariant();
        if (_open.TryGetValue(key, out var o) && (s.AtUtc - o.Start).TotalSeconds >= _window) { done.Add(Close(o)); _open.Remove(key); o = null; }
        if (o is null) { o = new Open { Start = s.AtUtc, User = s.User!, Session = s.SessionId, Owner = s.Owner }; _open[key] = o; }
        o.Last = s.AtUtc; o.Changes += s.Changes;
        if (s.Kinds.Contains("text")) o.Text += s.Changes; if (s.Kinds.Contains("files")) o.Files += s.Changes; if (s.Kinds.Contains("image")) o.Image += s.Changes;
        if (s.Kinds.Contains("other")) o.Other += s.Changes;
        return done;
    }

    public List<ClipboardWindow> Flush(DateTime nowUtc)
    {
        var done = new List<ClipboardWindow>();
        foreach (var (k, o) in _open.ToList()) if ((nowUtc - o.Start).TotalSeconds >= _window) { done.Add(Close(o)); _open.Remove(k); }
        return done;
    }

    private static ClipboardWindow Close(Open o) => new(o.Start, o.Last, o.User, o.Session, o.Owner, o.Changes, o.Text, o.Files, o.Image, o.Other);
}

/// <summary>Bounded in-memory buffer between the pipe server (writes) and the clipboard source (drains).</summary>
public sealed class ClipboardBuffer
{
    private readonly ConcurrentQueue<ClipboardSample> _q = new(); private const int Max = 5000;
    public void Add(ClipboardSample s) { if (_q.Count < Max) _q.Enqueue(s); }
    public IReadOnlyList<ClipboardSample> Drain(int max) { var r = new List<ClipboardSample>(); while (r.Count < max && _q.TryDequeue(out var s)) r.Add(s); return r; }
}

/// <summary>
/// The clipboard DLP source: <c>clipboard_activity</c> events = "this user's application X changed the clipboard N times in a minute (text / files / image)". No content, no sizes, no destination
/// (where something is pasted cannot be seen without reading input and is not attempted). When the owner is <c>rdpclip.exe</c> the change came through Remote Desktop clipboard redirection:
/// that is reported as <c>via = rdp_clipboard</c>, so a Remote Desktop session (access) can be told apart from data actually moving through it.
/// </summary>
public sealed class ClipboardSource : IDlpSource
{
    private readonly ClipboardBuffer _buf; private readonly Func<DateTime> _now; private readonly string? _host; private ClipboardAggregator? _agg; private int _win; private long _seq;
    public ClipboardSource(ClipboardBuffer buf, Func<DateTime>? now = null, string? host = null) { _buf = buf; _now = now ?? (() => DateTime.UtcNow); _host = host; }

    public string Name => "clipboard";
    public bool IsEnabled(DlpConfig cfg) => cfg.Clipboard.Enabled;
    public bool Prepare(DlpConfig cfg, out string? problem) { problem = null; return true; }

    public IReadOnlyList<(long Position, DlpEvent Event)> ReadNew(long afterPosition, int max, DlpConfig cfg)
    {
        if (_agg is null || _win != cfg.Clipboard.EffectiveWindowSeconds) { _agg = new ClipboardAggregator(cfg.Clipboard.EffectiveWindowSeconds); _win = cfg.Clipboard.EffectiveWindowSeconds; }
        var windows = new List<ClipboardWindow>();
        foreach (var s in _buf.Drain(5000)) windows.AddRange(_agg.Add(s));
        windows.AddRange(_agg.Flush(_now()));
        var res = new List<(long, DlpEvent)>();
        foreach (var w in windows)
        {
            string? proc = w.Owner; string? app = proc is null ? null : proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? proc[..^4] : proc;
            var d = new Dictionary<string, object?>
            {
                ["user"] = w.User, ["session_id"] = (long)w.SessionId, ["process"] = proc, ["app"] = app, ["changes"] = (long)w.Changes, ["text"] = (long)w.Text, ["files"] = (long)w.Files, ["image"] = (long)w.Image, ["other"] = (long)w.Other,
                ["start"] = w.StartUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), ["end"] = w.EndUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), ["via"] = string.Equals(app, "rdpclip", StringComparison.OrdinalIgnoreCase) ? "rdp_clipboard" : "local",
            };
            string uid = DlpEvent.MakeUid("clip", _host, w.User, w.Owner, w.StartUtc.Ticks, w.EndUtc.Ticks, w.Changes);
            _seq = Math.Max(_seq + 1, Math.Max(w.StartUtc.Ticks, _now().Ticks));
            res.Add((_seq, new DlpEvent(uid, "clipboard_activity", w.StartUtc, _host, d)));
        }
        return res.Where(r => r.Item1 > afterPosition).OrderBy(r => r.Item1).Take(max).ToList();
    }
}
