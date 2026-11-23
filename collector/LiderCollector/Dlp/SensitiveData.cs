using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace LiderCollector.Dlp;

/// <summary>
/// Sensitive data discovery, done ON THE COMPUTER: the file is read locally, matched against the rules and only the RESULT leaves the computer
/// (rule name + how many matches). The matched values, the file content and any excerpt are never stored, logged or sent.
/// Every match is validated (checksum / issuer rules), not just pattern-matched, to keep false positives low:
///   tckn  T.C. kimlik no: 11 digits, first digit not 0, both check digits correct
///   iban  mod-97 check; Turkish IBAN also needs TR + 26 characters
///   card  13-19 digits, Luhn check, a known issuer prefix, not a run of one digit
/// </summary>
public static class SensitiveDetectors
{
    public static readonly string[] AllRules = { "tckn", "iban", "card" };

    public static bool IsTckn(string s)
    {
        if (s.Length != 11 || s[0] == '0' || s.Any(c => c < '0' || c > '9')) return false;
        int[] d = s.Select(c => c - '0').ToArray();
        int odd = d[0] + d[2] + d[4] + d[6] + d[8], even = d[1] + d[3] + d[5] + d[7];
        int c10 = (((odd * 7 - even) % 10) + 10) % 10;
        int c11 = d.Take(10).Sum() % 10;
        return d[9] == c10 && d[10] == c11;
    }

    public static bool IsIban(string raw)
    {
        string s = new string(raw.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        if (s.Length < 15 || s.Length > 34 || !char.IsLetter(s[0]) || !char.IsLetter(s[1]) || !char.IsDigit(s[2]) || !char.IsDigit(s[3])) return false;
        if (s.Any(c => !char.IsAsciiLetterOrDigit(c))) return false;
        if (s.StartsWith("TR") && (s.Length != 26 || s.Skip(2).Any(c => !char.IsDigit(c)))) return false;
        string r = s[4..] + s[..4]; int rem = 0;
        foreach (char c in r)
        {
            int v = char.IsDigit(c) ? c - '0' : c - 'A' + 10;
            rem = v < 10 ? (rem * 10 + v) % 97 : (rem * 100 + v) % 97;
        }
        return rem == 1;
    }

    public static bool IsCard(string digits)
    {
        if (digits.Length < 13 || digits.Length > 19 || digits.Any(c => c < '0' || c > '9')) return false;
        if (digits.All(c => c == digits[0])) return false;
        if (!KnownIssuer(digits)) return false;
        int sum = 0; bool dbl = false;
        for (int i = digits.Length - 1; i >= 0; i--) { int n = digits[i] - '0'; if (dbl) { n *= 2; if (n > 9) n -= 9; } sum += n; dbl = !dbl; }
        return sum % 10 == 0;
    }

    private static bool KnownIssuer(string d)
    {
        int p2 = int.Parse(d[..2]), p4 = int.Parse(d[..4]);
        return d[0] == '4'                                    // Visa
            || (p2 >= 51 && p2 <= 55) || (p4 >= 2221 && p4 <= 2720)   // Mastercard
            || p2 == 34 || p2 == 37                           // American Express
            || p4 == 6011 || p2 == 65 || p2 == 62             // Discover / UnionPay
            || p4 == 9792;                                    // Troy (Turkey)
    }

    private static readonly Regex Digits11 = new(@"(?<![0-9])[1-9][0-9]{10}(?![0-9])", RegexOptions.Compiled);
    private static readonly Regex CardLike = new(@"(?<![0-9])[0-9](?:[ \-]?[0-9]){12,18}(?![0-9])", RegexOptions.Compiled);
    private static readonly Regex IbanLike = new(@"(?<![A-Za-z0-9])[A-Za-z]{2}[0-9]{2}(?:[ ]?[A-Za-z0-9]{4}){2,7}(?:[ ]?[A-Za-z0-9]{1,4})?(?![A-Za-z0-9])", RegexOptions.Compiled);

    /// <summary>Counts validated matches per rule in the text. Only counts leave this method; the matched text is discarded.</summary>
    public static Dictionary<string, int> Count(string text, IEnumerable<string>? rules = null, IReadOnlyList<DlpConfig.CustomRule>? custom = null)
    {
        var want = new HashSet<string>((rules ?? AllRules).Select(r => r.ToLowerInvariant()));
        var res = new Dictionary<string, int>();
        if (string.IsNullOrEmpty(text)) return res;
        if (custom is { Count: > 0 }) foreach (var c in custom) { int n = CountCustom(text, c); if (n >= Math.Max(1, c.Min)) res[c.Key] = n; }
        if (want.Contains("tckn")) { int n = Digits11.Matches(text).Count(m => IsTckn(m.Value)); if (n > 0) res["tckn"] = n; }
        if (want.Contains("iban")) { int n = IbanLike.Matches(text).Count(m => IsIban(m.Value)); if (n > 0) res["iban"] = n; }
        if (want.Contains("card"))
        {
            int n = CardLike.Matches(text).Count(m => IsCard(new string(m.Value.Where(char.IsDigit).ToArray())));
            if (n > 0) res["card"] = n;
        }
        return res;
    }

    private static readonly Dictionary<string, Regex?> RegexCache = new();

    /// <summary>Organisation-specific rule. Regex runs in the linear-time engine (no look-around / back-references, so no catastrophic backtracking) with a time limit; a pattern the engine rejects is ignored, never guessed. Keywords: case-insensitive, counted by occurrence.</summary>
    public static int CountCustom(string text, DlpConfig.CustomRule c)
    {
        try
        {
            if (c.Kind == "keyword")
            {
                int n = 0;
                foreach (var w in c.Pattern.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(50))
                { if (w.Length < 3) continue; int i = 0; while ((i = text.IndexOf(w, i, StringComparison.OrdinalIgnoreCase)) >= 0) { n++; i += w.Length; if (n >= 100000) return n; } }
                return n;
            }
            if (c.Kind != "regex" || c.Pattern.Length is 0 or > 200) return 0;
            Regex? re; lock (RegexCache)
            {
                if (!RegexCache.TryGetValue(c.Pattern, out re))
                {
                    try { re = new Regex(c.Pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(500)); if (re.IsMatch("")) re = null; } catch { re = null; }
                    RegexCache[c.Pattern] = re;
                }
            }
            return re is null ? 0 : Math.Min(100000, re.Matches(text).Count);
        }
        catch { return 0; }   // timeout or any engine error: the rule simply does not fire
    }

    /// <summary>"tckn:2,iban:1" - the wire form (scalar string: the server accepts only scalar fields). Rules sorted for a stable event id.</summary>
    public static string ToWire(IReadOnlyDictionary<string, int> counts) => string.Join(",", counts.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key}:{k.Value}"));
}

/// <summary>Reads the text of a file for scanning: plain text formats and the XML of docx / xlsx. Bounded: a size cap, an extension allow-list, never throws.</summary>
public static class SensitiveTextReader
{
    public static readonly string[] DefaultExtensions = { ".txt", ".csv", ".json", ".xml", ".log", ".docx", ".xlsx" };
    private static readonly Regex Tags = new("<[^>]+>", RegexOptions.Compiled);

    public static string? Read(string path, long maxBytes)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length == 0 || fi.Length > maxBytes) return null;
            string ext = fi.Extension.ToLowerInvariant();
            if (ext == ".docx") return Zip(path, e => e.FullName == "word/document.xml", maxBytes);
            if (ext == ".xlsx") return Zip(path, e => e.FullName == "xl/sharedStrings.xml" || (e.FullName.StartsWith("xl/worksheets/sheet") && e.FullName.EndsWith(".xml")), maxBytes);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            char[] buf = new char[(int)Math.Min(maxBytes, int.MaxValue)]; int n = sr.ReadBlock(buf, 0, buf.Length);
            return new string(buf, 0, n);
        }
        catch { return null; }   // locked, deleted meanwhile, corrupt archive ...: the file is simply not scanned
    }

    private static string? Zip(string path, Func<ZipArchiveEntry, bool> pick, long maxBytes)
    {
        using var z = ZipFile.OpenRead(path); var sb = new StringBuilder(); long total = 0;
        foreach (var e in z.Entries.Where(pick))
        {
            if (e.Length > maxBytes * 4 || total > maxBytes * 4) continue;   // zip-bomb guard: uncompressed size is bounded
            using var s = e.Open(); using var r = new StreamReader(s, Encoding.UTF8);
            string xml = r.ReadToEnd(); total += xml.Length;
            sb.Append(Tags.Replace(xml, " ")).Append(' ');
        }
        return sb.Length == 0 ? null : sb.ToString();
    }
}

/// <summary>
/// DLP source "sensitive": scans ONLY the folders the policy names (an explicit scope - never the whole disk), at most <c>MaxFilesPerPoll</c> changed files per poll,
/// and reports a file only when a rule matched. Monitor only: nothing is moved, deleted, quarantined or blocked. Files already scanned (same size + modified time)
/// are skipped; a file with matches is marked done only after its event was delivered (the stored position moved past it), so a crash never loses a finding.
/// </summary>
public sealed class SensitiveSource : IDlpSource
{
    public string Name => "sensitive";
    private readonly string _indexPath; private readonly Func<DateTime> _now;
    private readonly Dictionary<string, string> _done; private readonly List<(long Pos, string Key, string Sig)> _pending = new();
    private long _lastPos; private readonly string? _host;

    public SensitiveSource(string dataPath, string? host = null, Func<DateTime>? now = null)
    {
        _indexPath = Path.Combine(dataPath, "dlp-sensitive-index.json"); _host = host; _now = now ?? (() => DateTime.UtcNow);
        try { _done = File.Exists(_indexPath) ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_indexPath)) ?? new() : new(); } catch { _done = new(); }
    }

    public bool IsEnabled(DlpConfig cfg) => cfg.Sensitive.Enabled;

    public bool Prepare(DlpConfig cfg, out string? problem)
    {
        var roots = cfg.Sensitive.EffectiveRoots();
        if (roots.Count == 0) { problem = "Taranacak klasör tanımlı değil (açık kapsam gerekir)."; return false; }
        if (!roots.Any(Directory.Exists)) { problem = "Tanımlı klasörlerin hiçbiri bulunamadı."; return false; }
        problem = null; return true;
    }

    public IReadOnlyList<(long Position, DlpEvent Event)> ReadNew(long afterPosition, int max, DlpConfig cfg)
    {
        var s = cfg.Sensitive; var res = new List<(long, DlpEvent)>(); bool dirty0 = false;
        // a finding is final only once the collector moved its position past it (= delivered or queued)
        foreach (var p in _pending.Where(p => p.Pos <= afterPosition).ToList()) { _done[p.Key] = p.Sig; _pending.Remove(p); dirty0 = true; }
        _pending.RemoveAll(p => p.Pos > afterPosition);   // not delivered yet: found (and sent with the same event id) again below
        _lastPos = afterPosition;
        var rules = s.Rules.Count > 0 ? s.Rules : SensitiveDetectors.AllRules.ToList(); long maxBytes = Math.Max(1, s.MaxFileMb) * 1024L * 1024L; int scanned = 0; bool dirty = dirty0;
        foreach (var root in s.EffectiveRoots().Where(Directory.Exists))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.Temporary | FileAttributes.ReparsePoint }); }
            catch { continue; }
            foreach (var f in files)
            {
                if (scanned >= s.EffectiveMaxFilesPerPoll || res.Count >= max) return Done(res, dirty);
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (!s.EffectiveExtensions.Contains(ext)) continue;
                FileInfo fi; try { fi = new FileInfo(f); } catch { continue; }
                if (!fi.Exists || fi.Length == 0 || fi.Length > maxBytes) continue;
                string sig = fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
                if (_done.TryGetValue(f, out var old) && old == sig) continue;
                scanned++;
                var counts = SensitiveDetectors.Count(SensitiveTextReader.Read(f, maxBytes) ?? "", rules, s.Custom);
                if (counts.Count == 0) { _done[f] = sig; dirty = true; continue; }       // nothing found: done, no event
                string wire = SensitiveDetectors.ToWire(counts);
                long pos = ++_lastPos; _pending.Add((pos, f, sig));
                string? name = DlpPrivacy.Name(Path.GetFileName(f), cfg.Files.PathMode == "full" ? "full" : "hash");
                var data = new Dictionary<string, object?>
                {
                    ["name"] = name, ["extension"] = ext.TrimStart('.'), ["size_bytes"] = fi.Length, ["sensitive_rules"] = wire, ["root_kind"] = "scan",
                    ["path"] = cfg.Files.PathMode == "full" ? f : null, ["classification"] = "sensitive",
                };
                res.Add((pos, new DlpEvent(DlpEvent.MakeUid("sd", f, sig, wire), "sensitive_detected", _now(), _host, data)));
            }
        }
        return Done(res, dirty);
    }

    private IReadOnlyList<(long, DlpEvent)> Done(List<(long, DlpEvent)> res, bool dirty)
    {
        if (dirty || _pending.Count == 0) Persist();
        return res;
    }

    private void Persist()
    {
        try { string tmp = _indexPath + ".tmp"; File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(_done)); File.Move(tmp, _indexPath, overwrite: true); } catch { /* the index is an optimisation: a lost write only means a file is scanned again */ }
    }
}
