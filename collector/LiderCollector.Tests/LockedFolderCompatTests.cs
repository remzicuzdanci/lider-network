using System.Security.AccessControl;
using System.Security.Principal;
using LiderCollector.Core;
using Serilog;
using Xunit;

namespace LiderCollector.Tests;

/// <summary>
/// A 1.8.0 per-user helper still creates the data folder and a file logger at start. When the folder is locked (repair applied before 1.8.1), that start-up must not fail,
/// otherwise application-usage collection would silently stop.
/// </summary>
public class LockedFolderCompatTests
{
    [Fact]
    public void The_start_up_of_an_older_helper_survives_a_folder_the_user_cannot_access()
    {
        string root = Path.Combine(Path.GetTempPath(), "lc-locked-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var di = new DirectoryInfo(root);
        var only = new DirectorySecurity();
        only.SetAccessRuleProtection(true, false);
        only.AddAccessRule(new FileSystemAccessRule(DataDirectorySecurity.LocalSystem, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        di.SetAccessControl(only);                                                 // the current user has no access any more
        try
        {
            Assert.ThrowsAny<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(root, "probe.txt"), "x"));
            Directory.CreateDirectory(root);                                       // what 1.8.0 does first: must not throw for an existing folder
            using var logger = new LoggerConfiguration()
                .WriteTo.File(Path.Combine(root, "logs", "collector-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30)
                .CreateLogger();
            logger.Information("the helper keeps running without its file log");   // and writing must not throw either
        }
        finally
        {
            var open = new DirectorySecurity();                                    // we own the folder: give ourselves access back to clean up
            open.SetAccessRuleProtection(true, false);
            open.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            di.SetAccessControl(open);
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
