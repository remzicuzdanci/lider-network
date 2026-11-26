using System.Security.AccessControl;
using System.Security.Principal;

namespace LiderCollector.Core;

/// <summary>
/// Locks %ProgramData%\LiderCollector down to SYSTEM and Administrators.
///
/// Why (found on a pilot computer, 2026-11-26): the folder inherited the ProgramData permissions, so every local user could READ the files (secure.dat is protected with the
/// machine-wide DPAPI key, so any local process could decrypt it) and could CREATE files and sub-folders in it. A folder a normal user creates is owned by that user, and the
/// self-updater runs a copy of the Collector from a sub-folder of this directory as SYSTEM.
///
/// What it does, every service start (idempotent): inheritance off, only the allowed identities (full control), owner reset, every child back to inherited-only permissions,
/// links (junctions / symbolic links) removed without ever following them. When the folder WAS exposed, additionally: the "updates" folder is deleted (nothing in it is kept
/// unless an update is in progress) and bootstrap files a non-administrator owns (enrollment.json, transport-policy.json) are set aside, never used.
/// </summary>
public static class DataDirectorySecurity
{
    public static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    public static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly string[] BootstrapFiles = { "enrollment.json", "transport-policy.json", "rollout.json" };

    public sealed class Result
    {
        public bool WasExposed { get; set; }
        public int ItemsReset { get; set; }
        public int LinksRemoved { get; set; }
        public bool UpdatesRemoved { get; set; }
        public List<string> Quarantined { get; } = new();
        public List<string> Errors { get; } = new();
        public bool Clean => Errors.Count == 0;
    }

    /// <summary>True when the folder inherits permissions or lets anyone outside <paramref name="allowed"/> in.</summary>
    public static bool IsExposed(string directory, IReadOnlyCollection<SecurityIdentifier>? allowed = null)
    {
        var ok = allowed ?? new[] { LocalSystem, Administrators };
        var sec = new DirectoryInfo(directory).GetAccessControl(AccessControlSections.Access);
        if (!sec.AreAccessRulesProtected) return true;
        return sec.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Any(r => r.AccessControlType == AccessControlType.Allow && (int)r.FileSystemRights != 0 && !ok.Contains((SecurityIdentifier)r.IdentityReference));
    }

    /// <param name="owner">new owner of everything (needs the privilege to take ownership); null leaves owners as they are</param>
    public static Result Harden(string directory, IReadOnlyCollection<SecurityIdentifier>? allowed = null, SecurityIdentifier? owner = null)
    {
        var result = new Result();
        var ok = allowed ?? new[] { LocalSystem, Administrators };
        try
        {
            var root = new DirectoryInfo(directory);
            if (!root.Exists) root.Create();
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0) { result.Errors.Add("the data directory itself is a link: refusing to touch it"); return result; }
            result.WasExposed = IsExposed(directory, ok);

            // who owns the bootstrap files BEFORE anything changes: only files an allowed identity owns can be trusted when the folder was open
            var foreign = new List<string>();
            if (result.WasExposed)
                foreach (var name in BootstrapFiles)
                {
                    var f = new FileInfo(Path.Combine(directory, name));
                    if (!f.Exists) continue;
                    try { if (f.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier o || !ok.Contains(o)) foreign.Add(f.FullName); }
                    catch { foreign.Add(f.FullName); }
                }

            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in ok)
                sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            if (owner is not null) TryOwner(() => { var s = new DirectorySecurity(); s.SetOwner(owner); root.SetAccessControl(s); }, directory, result);
            root.SetAccessControl(sec);

            ResetChildren(root, owner, result);

            if (result.WasExposed)
            {
                var updates = Path.Combine(directory, "updates");
                if (Directory.Exists(updates) && !File.Exists(Path.Combine(directory, "update-journal.json")) && !File.Exists(Path.Combine(directory, "update-plan.json")))
                {
                    try { Directory.Delete(updates, recursive: true); result.UpdatesRemoved = true; } catch (Exception ex) { result.Errors.Add("updates: " + ex.Message); }
                }
                foreach (var path in foreign)
                {
                    try { var to = path + ".quarantined-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"); File.Move(path, to); result.Quarantined.Add(Path.GetFileName(to)); }
                    catch (Exception ex) { result.Errors.Add(Path.GetFileName(path) + ": " + ex.Message); }
                }
            }
        }
        catch (Exception ex) { result.Errors.Add(ex.GetType().Name + ": " + ex.Message); }
        return result;
    }

    private static void ResetChildren(DirectoryInfo dir, SecurityIdentifier? owner, Result result)
    {
        FileSystemInfo[] children;
        try { children = dir.GetFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false }); }
        catch (Exception ex) { result.Errors.Add(dir.FullName + ": " + ex.Message); return; }
        foreach (var item in children)
        {
            try
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    // delete the LINK only (a non-recursive delete of a junction never touches its target)
                    if (item is DirectoryInfo link) Directory.Delete(link.FullName, recursive: false); else File.Delete(item.FullName);
                    result.LinksRemoved++;
                    continue;
                }
                if (item is DirectoryInfo d)
                {
                    if (owner is not null) TryOwner(() => { var s = new DirectorySecurity(); s.SetOwner(owner); d.SetAccessControl(s); }, d.FullName, result);
                    var ds = new DirectorySecurity();
                    ds.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);   // inherited rules only
                    d.SetAccessControl(ds);
                    result.ItemsReset++;
                    ResetChildren(d, owner, result);
                }
                else
                {
                    var f = (FileInfo)item;
                    if (owner is not null) TryOwner(() => { var s = new FileSecurity(); s.SetOwner(owner); f.SetAccessControl(s); }, f.FullName, result);
                    var fs = new FileSecurity();
                    fs.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                    f.SetAccessControl(fs);
                    result.ItemsReset++;
                }
            }
            catch (Exception ex) { result.Errors.Add(item.FullName + ": " + ex.Message); }
        }
    }

    private static void TryOwner(Action set, string path, Result result)
    {
        try { set(); } catch (Exception ex) { result.Errors.Add("owner " + path + ": " + ex.Message); }
    }
}
