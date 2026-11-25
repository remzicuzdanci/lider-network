using System.IO.Compression;
using System.Text.Json;
using LiderCollector.Dlp;
using Xunit;

namespace LiderCollector.Tests;

public class SensitiveDetectorTests
{
    [Theory]
    [InlineData("10000000146", true)]
    [InlineData("10000000147", false)]   // wrong 11th digit
    [InlineData("10000000156", false)]   // wrong 10th digit
    [InlineData("01234567890", false)]   // leading zero
    [InlineData("1234567890", false)]    // 10 digits
    [InlineData("11111111111", false)]
    public void Tckn_needs_both_check_digits(string v, bool ok) => Assert.Equal(ok, SensitiveDetectors.IsTckn(v));

    [Theory]
    [InlineData("TR330006100519786457841326", true)]
    [InlineData("TR33 0006 1005 1978 6457 8413 26", true)]
    [InlineData("TR330006100519786457841327", false)]   // checksum
    [InlineData("TR3300061005197864578413", false)]     // Turkish IBAN must be 26 characters
    [InlineData("GB82WEST12345698765432", true)]
    [InlineData("GB82WEST12345698765433", false)]
    public void Iban_uses_mod97_and_the_turkish_length(string v, bool ok) => Assert.Equal(ok, SensitiveDetectors.IsIban(v));

    [Theory]
    [InlineData("4111111111111111", true)]    // Visa test number
    [InlineData("5555555555554444", true)]    // Mastercard
    [InlineData("378282246310005", true)]     // Amex
    [InlineData("4111111111111112", false)]   // Luhn
    [InlineData("0000000000000000", false)]
    [InlineData("4444444444444444", false)]   // one repeated digit
    [InlineData("1234567812345670", false)]   // no known issuer
    [InlineData("411111111111", false)]       // too short
    public void Card_needs_luhn_issuer_and_no_repeated_digit(string v, bool ok) => Assert.Equal(ok, SensitiveDetectors.IsCard(v));

    [Fact]
    public void Count_finds_validated_matches_in_free_text_with_separators_and_ignores_look_alikes()
    {
        string text = "Müşteri: TC 10000000146, kart 4111 1111 1111 1111, IBAN TR33 0006 1005 1978 6457 8413 26. Sipariş no 20261123123, telefon 05321234567, kod 12345678901.";
        var c = SensitiveDetectors.Count(text);
        Assert.Equal(1, c["tckn"]); Assert.Equal(1, c["card"]); Assert.Equal(1, c["iban"]);
        Assert.Equal(3, c.Count);
    }

    [Fact]
    public void An_eleven_digit_number_inside_a_longer_digit_run_is_not_a_tckn_and_rules_can_be_limited()
    {
        Assert.False(SensitiveDetectors.Count("x110000000146y").ContainsKey("tckn"));      // 12 digits
        var only = SensitiveDetectors.Count("10000000146 4111111111111111", new[] { "card" });
        Assert.Equal(new[] { "card" }, only.Keys.ToArray());
        Assert.Empty(SensitiveDetectors.Count(""));
    }

    [Fact]
    public void The_wire_form_is_stable_and_carries_only_rule_and_count()
    {
        var w = SensitiveDetectors.ToWire(new Dictionary<string, int> { ["tckn"] = 2, ["card"] = 1, ["iban"] = 3 });
        Assert.Equal("card:1,iban:3,tckn:2", w);
    }
}

public class SensitiveScanTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lider-sd-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _data; private readonly string _scan;
    public SensitiveScanTests() { _data = Path.Combine(_dir, "data"); _scan = Path.Combine(_dir, "scope"); Directory.CreateDirectory(_data); Directory.CreateDirectory(_scan); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private DlpConfig Cfg() { var c = new DlpConfig { Enabled = true }; c.Sensitive.Enabled = true; c.Sensitive.Paths = new() { _scan }; return c; }
    private SensitiveSource Src() => new(_data, "PC01", () => new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc));

    private static void Docx(string path, string text)
    {
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        var e = z.CreateEntry("word/document.xml"); using var w = new StreamWriter(e.Open());
        w.Write($"<w:document><w:body><w:p><w:r><w:t>{text}</w:t></w:r></w:p></w:body></w:document>");
    }

    [Fact]
    public void Everything_is_off_and_scopeless_by_default_and_the_policy_cannot_enable_it_without_the_master_switch()
    {
        var c = new DlpConfig(); Assert.False(c.Sensitive.Enabled); Assert.Empty(c.Sensitive.EffectiveRoots());
        var p = new DlpPolicyDto { Enabled = false, Sensitive = new() { Enabled = true, Paths = new() { _scan } } };
        DlpPolicy.Apply(c, p); Assert.False(c.Sensitive.Enabled);
        p.Enabled = true; DlpPolicy.Apply(c, p); Assert.True(c.Sensitive.Enabled); Assert.Single(c.Sensitive.Paths);
        var s = Src(); Assert.False(s.Prepare(new DlpConfig { Enabled = true, Sensitive = { Enabled = true } }, out var problem)); Assert.Contains("kapsam", problem);
    }

    [Fact]
    public void Text_docx_and_xlsx_are_read_and_a_finding_never_carries_the_matched_value()
    {
        File.WriteAllText(Path.Combine(_scan, "musteriler.csv"), "ad;tc\nAli;10000000146\nVeli;10000000146\n");
        Docx(Path.Combine(_scan, "sozlesme.docx"), "IBAN TR33 0006 1005 1978 6457 8413 26");
        File.WriteAllText(Path.Combine(_scan, "temiz.txt"), "bu dosyada hassas veri yok");
        File.WriteAllText(Path.Combine(_scan, "resim.png"), "10000000146");   // extension not in scope
        var ev = Src().ReadNew(0, 50, Cfg());
        Assert.Equal(2, ev.Count);
        var byExt = ev.ToDictionary(e => (string)e.Event.Data["extension"]!, e => e.Event);
        Assert.Equal("tckn:2", byExt["csv"].Data["sensitive_rules"]); Assert.Equal("iban:1", byExt["docx"].Data["sensitive_rules"]);
        Assert.All(ev, e => { Assert.Equal("sensitive_detected", e.Event.Type); Assert.Equal("PC01", e.Event.Host); });
        string wire = JsonSerializer.Serialize(ev.Select(e => e.Event.ToWire()));
        Assert.DoesNotContain("10000000146", wire); Assert.DoesNotContain("TR33", wire); Assert.DoesNotContain("Ali", wire);
    }

    [Fact]
    public void A_finding_is_final_only_after_its_position_was_stored_so_a_failed_delivery_never_loses_it_and_a_resend_has_the_same_id()
    {
        File.WriteAllText(Path.Combine(_scan, "a.txt"), "TC 10000000146");
        var s = Src(); var first = s.ReadNew(0, 50, Cfg()); Assert.Single(first);
        var again = s.ReadNew(0, 50, Cfg());                                   // not delivered: position still 0
        Assert.Single(again); Assert.Equal(first[0].Event.Uid, again[0].Event.Uid);
        var done = s.ReadNew(again[0].Position, 50, Cfg()); Assert.Empty(done);   // delivered: not reported again
        var restarted = Src().ReadNew(again[0].Position, 50, Cfg()); Assert.Empty(restarted);   // and the index survives a restart
        File.WriteAllText(Path.Combine(_scan, "a.txt"), "TC 10000000146 ve yeni satır"); Assert.Single(Src().ReadNew(again[0].Position, 50, Cfg()));   // changed file: scanned again
    }

    [Fact]
    public void Limits_hold_large_files_are_skipped_and_the_per_poll_budget_is_respected()
    {
        var c = Cfg(); c.Sensitive.MaxFileMb = 1; c.Sensitive.MaxFilesPerPoll = 2;
        File.WriteAllText(Path.Combine(_scan, "big.txt"), new string('x', 2 * 1024 * 1024) + " 10000000146");
        for (int i = 0; i < 5; i++) File.WriteAllText(Path.Combine(_scan, $"f{i}.txt"), "10000000146");
        var s = Src(); var ev = s.ReadNew(0, 50, c);
        Assert.Equal(2, ev.Count);                                              // budget: 2 files per poll
        Assert.DoesNotContain(ev, e => (string)e.Event.Data["extension"]! == "txt" && ((long)e.Event.Data["size_bytes"]!) > 1024 * 1024);
        var rest = s.ReadNew(ev[^1].Position, 50, c); Assert.Equal(2, rest.Count);
    }
}

public class SensitiveCustomRuleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lider-sdc-" + Guid.NewGuid().ToString("N")[..8]);
    public SensitiveCustomRuleTests() { Directory.CreateDirectory(Path.Combine(_dir, "data")); Directory.CreateDirectory(Path.Combine(_dir, "scope")); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private static DlpConfig.CustomRule R(string key, string kind, string pattern, int min = 1) => new(key, kind, pattern, min);

    [Fact]
    public void Keywords_are_counted_case_insensitively_and_min_matches_is_respected()
    {
        var kw = R("custom_1", "keyword", "gizli teklif\nproje atlas");
        var c = SensitiveDetectors.Count("Bu GİZLİ TEKLİF farklı yazılmış. Gizli teklif ve Proje Atlas, gizli teklif.", new string[0], new[] { kw });
        Assert.Equal(3, c["custom_1"]);   // the dotted-I spelling is a different word; the three plain ones count
        var c2 = SensitiveDetectors.Count("gizli teklif, proje atlas, Gizli Teklif", new string[0], new[] { kw });
        Assert.Equal(3, c2["custom_1"]);
        Assert.False(SensitiveDetectors.Count("gizli teklif", new string[0], new[] { R("custom_2", "keyword", "gizli teklif", 2) }).ContainsKey("custom_2"));
        Assert.Empty(SensitiveDetectors.Count("hiçbiri", new string[0], new[] { kw }));
    }

    [Fact]
    public void Regex_rules_run_in_the_linear_time_engine_and_unsafe_or_empty_matching_patterns_are_ignored()
    {
        Assert.Equal(2, SensitiveDetectors.Count("PRJ-1234-AB ve PRJ-9999-ZZ, PRJ-12-AB değil", new string[0], new[] { R("custom_3", "regex", "PRJ-[0-9]{4}-[A-Z]{2}") })["custom_3"]);
        Assert.Empty(SensitiveDetectors.Count("abc", new string[0], new[] { R("custom_4", "regex", "(?=a)a") }));      // look-around: rejected by the engine
        Assert.Empty(SensitiveDetectors.Count("abc", new string[0], new[] { R("custom_5", "regex", "a*") }));         // matches the empty string: would fire everywhere
        Assert.Empty(SensitiveDetectors.Count("abc", new string[0], new[] { R("custom_6", "regex", "(") }));          // invalid
        var sw = System.Diagnostics.Stopwatch.StartNew();
        SensitiveDetectors.Count(new string('a', 60000) + "b", new string[0], new[] { R("custom_7", "regex", "(a+)+$") });   // catastrophic for a backtracking engine
        Assert.True(sw.ElapsedMilliseconds < 3000, "bounded time: " + sw.ElapsedMilliseconds + " ms");
    }

    [Fact]
    public void The_policy_delivers_only_well_formed_custom_rules_and_only_with_the_master_switch()
    {
        var p = new DlpPolicyDto { Enabled = true, Sensitive = new() { Enabled = true, Paths = new() { Path.Combine(_dir, "scope") }, Custom = new() {
            new() { Key = "custom_12", Kind = "keyword", Pattern = "gizli", Min = 1 }, new() { Key = "evil", Kind = "regex", Pattern = "x" }, new() { Key = "custom_13", Kind = "script", Pattern = "x" }, new() { Key = "custom_14", Kind = "regex", Pattern = "" } } } };
        var c = new DlpConfig(); DlpPolicy.Apply(c, p);
        Assert.Single(c.Sensitive.Custom); Assert.Equal("custom_12", c.Sensitive.Custom[0].Key);
        p.Enabled = false; DlpPolicy.Apply(c, p); Assert.False(c.Sensitive.Enabled);
    }

    [Fact]
    public void A_scan_with_a_custom_rule_reports_only_the_rule_key_and_the_count()
    {
        File.WriteAllText(Path.Combine(_dir, "scope", "plan.txt"), "Proje ATLAS bütçesi: PRJ-1234-AB. proje atlas gizli.");
        var cfg = new DlpConfig { Enabled = true }; cfg.Sensitive.Enabled = true; cfg.Sensitive.Paths = new() { Path.Combine(_dir, "scope") }; cfg.Sensitive.Rules = new() { "card" };
        cfg.Sensitive.Custom = new() { R("custom_21", "keyword", "proje atlas"), R("custom_22", "regex", "PRJ-[0-9]{4}-[A-Z]{2}") };
        var ev = new SensitiveSource(Path.Combine(_dir, "data"), "PC01").ReadNew(0, 50, cfg);
        Assert.Single(ev); Assert.Equal("custom_21:2,custom_22:1", ev[0].Event.Data["sensitive_rules"]);
        string wire = JsonSerializer.Serialize(ev[0].Event.ToWire()); Assert.DoesNotContain("ATLAS", wire, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("1234", wire);
    }
}

[Collection("DlpPolicyStatics")]
public class DlpPolicyDeploymentStatusTests
{
    [Theory]
    [InlineData("0123456789abcdef", true)]
    [InlineData("0123456789ABCDEF", false)]   // lower case hex only
    [InlineData("0123456789abcde", false)]
    [InlineData("0123456789abcdeg", false)]
    [InlineData(null, false)]
    public void Only_a_16_character_lower_case_hex_fingerprint_is_accepted(string? h, bool ok) => Assert.Equal(ok ? h : null, DlpPolicy.SanitizeHash(h));

    [Fact]
    public void The_heartbeat_carries_the_policy_fingerprint_as_its_own_source_and_nothing_when_there_is_nothing_to_say()
    {
        var before = DlpPolicy.AppliedHash; var beforeLive = DlpPolicy.Live;
        try
        {
            DlpPolicy.AppliedHash = null; DlpPolicy.Live = null;
            Assert.Null(DlpPolicy.WithPolicyStatus(null));
            var src = new[] { new DlpSourceStatus("files", "ok", null, DateTime.UtcNow) };
            Assert.Single(DlpPolicy.WithPolicyStatus(src)!);
            DlpPolicy.AppliedHash = "0123456789abcdef";
            var l = DlpPolicy.WithPolicyStatus(src)!; Assert.Equal(2, l.Count);
            var json = System.Text.Json.JsonSerializer.Serialize(l); Assert.Contains("\"source\":\"policy\"", json); Assert.Contains("0123456789abcdef", json);
            Assert.Single(DlpPolicy.WithPolicyStatus(null)!);
        }
        finally { DlpPolicy.AppliedHash = before; DlpPolicy.Live = beforeLive; }
    }
}
