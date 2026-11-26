using System.Security.AccessControl;
using System.Security.Principal;
using LiderCollector.Core;
using LiderCollector.Modules;
using Xunit;

namespace LiderCollector.Tests;

/// <summary>
/// The data folder is locked to the allowed identities only. The tests run without elevation, so the current user stands in for "SYSTEM + Administrators" in the allowed
/// set; the rules under test (inheritance off, foreign access removed, children reset, links removed without following) are the same.
/// </summary>
public class DataDirectorySecurityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lc-acl-" + Guid.NewGuid().ToString("N"));
    private static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User!;
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier[] Allowed = { DataDirectorySecurity.LocalSystem, DataDirectorySecurity.Administrators, Me };

    public DataDirectorySecurityTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { DataDirectorySecurity.Harden(_root, Allowed); Directory.Delete(_root, true); } catch { } }

    private string P(params string[] p) => Path.Combine(new[] { _root }.Concat(p).ToArray());

    private static void Grant(string dir, SecurityIdentifier sid, FileSystemRights rights)
    {
        var di = new DirectoryInfo(dir); var s = di.GetAccessControl();
        s.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        di.SetAccessControl(s);
    }

    private static List<SecurityIdentifier> Allows(FileSystemSecurity s) => s.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
        .Where(r => r.AccessControlType == AccessControlType.Allow).Select(r => (SecurityIdentifier)r.IdentityReference).Distinct().ToList();

    private void MakeExposed()
    {
        Grant(_root, Users, FileSystemRights.ReadAndExecute | FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories);
        Directory.CreateDirectory(P("logs"));
        File.WriteAllText(P("secure.dat"), "secret"); File.WriteAllText(P("collector.json"), "{}"); File.WriteAllText(P("logs", "collector-1.log"), "x");
        var f = new FileInfo(P("secure.dat")); var s = f.GetAccessControl(); s.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Read, AccessControlType.Allow)); f.SetAccessControl(s);   // an explicit rule on a child too
    }

    [Fact]
    public void An_exposed_folder_is_detected_and_after_hardening_only_the_allowed_identities_have_access_everywhere()
    {
        MakeExposed();
        Assert.True(DataDirectorySecurity.IsExposed(_root, Allowed));
        var r = DataDirectorySecurity.Harden(_root, Allowed);
        Assert.True(r.Clean, string.Join(" | ", r.Errors)); Assert.True(r.WasExposed); Assert.True(r.ItemsReset >= 4);
        Assert.False(DataDirectorySecurity.IsExposed(_root, Allowed));
        Assert.True(new DirectoryInfo(_root).GetAccessControl().AreAccessRulesProtected, "no inheritance from the parent");
        foreach (var sec in new FileSystemSecurity[] { new DirectoryInfo(_root).GetAccessControl(), new DirectoryInfo(P("logs")).GetAccessControl(),
            new FileInfo(P("secure.dat")).GetAccessControl(), new FileInfo(P("collector.json")).GetAccessControl(), new FileInfo(P("logs", "collector-1.log")).GetAccessControl() })
        {
            var who = Allows(sec);
            Assert.NotEmpty(who);                                            // the allowed ones still get in (nothing was locked out)
            Assert.All(who, sid => Assert.Contains(sid, Allowed));
        }
        Assert.Equal("secret", File.ReadAllText(P("secure.dat")));           // content untouched
        File.WriteAllText(P("new-after.txt"), "y");
        Assert.All(Allows(new FileInfo(P("new-after.txt")).GetAccessControl()), sid => Assert.Contains(sid, Allowed));   // new files inherit the locked rules
    }

    [Fact]
    public void Running_it_again_changes_nothing_that_matters_and_reports_the_folder_as_not_exposed()
    {
        MakeExposed(); DataDirectorySecurity.Harden(_root, Allowed);
        Directory.CreateDirectory(P("updates", "run")); File.WriteAllText(P("updates", "run", "keep.txt"), "k"); File.WriteAllText(P("enrollment.json"), "{}");
        var r = DataDirectorySecurity.Harden(_root, Allowed);
        Assert.True(r.Clean, string.Join(" | ", r.Errors)); Assert.False(r.WasExposed); Assert.False(r.UpdatesRemoved); Assert.Empty(r.Quarantined);
        Assert.True(File.Exists(P("updates", "run", "keep.txt")), "a secure folder keeps its update files"); Assert.True(File.Exists(P("enrollment.json")));
    }

    [Fact]
    public void An_exposed_updates_folder_is_removed_unless_an_update_is_in_progress()
    {
        MakeExposed(); Directory.CreateDirectory(P("updates", "run")); File.WriteAllText(P("updates", "run", "planted.dll"), "evil");
        Assert.True(DataDirectorySecurity.Harden(_root, Allowed).UpdatesRemoved);
        Assert.False(Directory.Exists(P("updates")));

        Grant(_root, Users, FileSystemRights.CreateFiles); var s = new DirectoryInfo(_root).GetAccessControl(); s.SetAccessRuleProtection(false, true); new DirectoryInfo(_root).SetAccessControl(s);
        Directory.CreateDirectory(P("updates", "abc")); File.WriteAllText(P("update-journal.json"), "{}");
        var r = DataDirectorySecurity.Harden(_root, Allowed);
        Assert.True(r.WasExposed); Assert.False(r.UpdatesRemoved); Assert.True(Directory.Exists(P("updates", "abc")), "a running update keeps its files");
    }

    [Fact]
    public void A_bootstrap_file_owned_by_someone_who_is_not_allowed_is_set_aside_when_the_folder_was_open()
    {
        MakeExposed(); File.WriteAllText(P("enrollment.json"), "{\"server_url\":\"https://attacker\"}"); File.WriteAllText(P("transport-policy.json"), "{}"); File.WriteAllText(P("rollout.json"), "{}");
        var withoutMe = new[] { DataDirectorySecurity.LocalSystem, DataDirectorySecurity.Administrators };   // the current user (owner of the files) is NOT allowed here
        var onlySystem = DataDirectorySecurity.IsExposed(_root, withoutMe);
        Assert.True(onlySystem);
        // harden with the real rule set minus the owner; keep the owner able to clean up afterwards
        var r = DataDirectorySecurity.Harden(_root, new[] { DataDirectorySecurity.LocalSystem, DataDirectorySecurity.Administrators, Users });
        Assert.False(File.Exists(P("enrollment.json"))); Assert.False(File.Exists(P("transport-policy.json"))); Assert.False(File.Exists(P("rollout.json")));
        Assert.Equal(3, r.Quarantined.Count); Assert.All(r.Quarantined, n => Assert.Contains(".quarantined-", n));
    }

    [Fact]
    public void A_junction_inside_the_folder_is_removed_and_its_target_is_never_touched()
    {
        string outside = _root + "-outside"; Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "victim.txt"), "v");
        try
        {
            MakeExposed();
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{P("link")}\" \"{outside}\"") { UseShellExecute = false, CreateNoWindow = true };
            using (var p = System.Diagnostics.Process.Start(psi)!) p.WaitForExit();
            Assert.True(Directory.Exists(P("link")), "the junction was created");
            var before = new FileInfo(Path.Combine(outside, "victim.txt")).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            var r = DataDirectorySecurity.Harden(_root, Allowed);
            Assert.Equal(1, r.LinksRemoved); Assert.False(Directory.Exists(P("link")));
            Assert.True(File.Exists(Path.Combine(outside, "victim.txt")));
            Assert.Equal(before, new FileInfo(Path.Combine(outside, "victim.txt")).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        }
        finally { try { Directory.Delete(outside, true); } catch { } }
    }

    [Fact]
    public void An_https_configuration_loses_allow_http_and_a_plain_http_one_is_left_alone()
    {
        var c = new CollectorConfig { ServerUrl = "https://192.168.20.61", AllowHttp = true };
        Assert.True(TransportPolicy.DropUnneededAllowHttp(c)); Assert.False(c.AllowHttp);
        Assert.False(TransportPolicy.DropUnneededAllowHttp(c));                                  // nothing left to change
        var h = new CollectorConfig { ServerUrl = "http://192.168.20.61", AllowHttp = true };
        Assert.False(TransportPolicy.DropUnneededAllowHttp(h)); Assert.True(h.AllowHttp);
        var empty = new CollectorConfig { ServerUrl = "", AllowHttp = true };
        Assert.False(TransportPolicy.DropUnneededAllowHttp(empty)); Assert.True(empty.AllowHttp);
    }

    [Fact]
    public void The_real_session_read_returns_the_signed_in_user_name_as_readable_text()
    {
        var sessions = SessionReader.Read();
        if (sessions.Count == 0) return;                                                          // a host without the session API (build agent)
        Assert.Contains(sessions, s => string.Equals(s.User, Environment.UserName, StringComparison.OrdinalIgnoreCase));
        Assert.All(sessions, s => Assert.All(s.User + (s.Domain ?? "") + (s.Client ?? ""), ch => Assert.True(ch < 0x2E80, $"unreadable character U+{(int)ch:X4} (ANSI bytes read as UTF-16)")));
    }
}
