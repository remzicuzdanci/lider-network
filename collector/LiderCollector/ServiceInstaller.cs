using System.Diagnostics;
using System.Reflection;

namespace LiderCollector;

/// <summary>
/// Installs and uninstalls the Windows Service using sc.exe.
/// Invoked when the executable is run with "install" or "uninstall" as the first argument.
/// Requires Administrator privileges.
/// </summary>
public static class ServiceInstaller
{
    private const string ServiceName = "LiderITONECollector";
    private const string DisplayName = "Lider IT ONE Collector";
    private const string Description = "Lider IT ONE Site Collector - hardware and software inventory agent";

    public static void Run(string[] args)
    {
        string cmd = args[0].ToLowerInvariant();

        switch (cmd)
        {
            case "install":
                Install(args.Length > 1 ? args[1..] : Array.Empty<string>());
                break;
            case "uninstall":
                Uninstall();
                break;
            default:
                Console.Error.WriteLine($"Unknown command: {cmd}");
                break;
        }
    }

    private static void Install(string[] extraArgs)
    {
        string exePath = Process.GetCurrentProcess().MainModule?.FileName
            ?? Assembly.GetExecutingAssembly().Location;

        Console.WriteLine($"Installing service: {DisplayName}");
        Console.WriteLine($"Executable: {exePath}");

        string args = string.Join(" ", extraArgs);
        string binPath = string.IsNullOrEmpty(args)
            ? $"\"{exePath}\""
            : $"\"{exePath}\" {args}";

        // Create the service
        RunSc($"create \"{ServiceName}\" binPath= \"{binPath}\" " +
              $"DisplayName= \"{DisplayName}\" start= auto");

        // Set description
        RunSc($"description \"{ServiceName}\" \"{Description}\"");

        // Configure failure actions: restart after 60s, up to 3 times
        RunSc($"failure \"{ServiceName}\" reset= 86400 " +
              $"actions= restart/60000/restart/60000/restart/60000");

        // Harden NTFS permissions on the DATA directory (%ProgramData%\LiderCollector\),
        // NOT installDir. Sensitive files (secure.dat, queue.db) live in dataPath.
        string dataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "LiderCollector");
        Directory.CreateDirectory(dataPath);
        HardenDataDirectory(dataPath);
        HardenDataFilePermissions(dataPath);

        Console.WriteLine("Service installed. Starting...");
        RunSc($"start \"{ServiceName}\"");
        Console.WriteLine("Done.");
    }

    private static void Uninstall()
    {
        Console.WriteLine($"Stopping and removing service: {ServiceName}");
        RunSc($"stop \"{ServiceName}\"");
        System.Threading.Thread.Sleep(2000);
        RunSc($"delete \"{ServiceName}\"");
        Console.WriteLine("Service removed.");
    }

    /// <summary>
    /// Restricts NTFS ACL on the data directory itself so that files created later
    /// (e.g. secure.dat, queue.db) inherit SYSTEM+Administrators-only access.
    /// </summary>
    private static void HardenDataDirectory(string directory)
    {
        if (!Directory.Exists(directory)) return;
        try
        {
            // (OI)(CI)(F) = object-inherit, container-inherit, full control
            // so new files and subdirectories created under dataPath inherit the ACE
            // SIDs, not names: the account names are localised (a Turkish Windows has no "Administrators").
            string args = $"\"{directory}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)(F) /grant:r *S-1-5-32-544:(OI)(CI)(F) /remove:g *S-1-5-32-545 *S-1-5-11 *S-1-1-0";
            var psi = new ProcessStartInfo("icacls.exe", args)
            {
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true,
            };
            using var proc = Process.Start(psi)!;
            string output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit();
            if (proc.ExitCode == 0)
                Console.WriteLine($"  Data directory ACL hardened: {directory}");
            else
                Console.Error.WriteLine($"  Directory ACL hardening failed: {output}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  Could not harden directory {directory}: {ex.Message}");
        }
    }

    /// <summary>
    /// Restricts NTFS ACL on sensitive data files so only SYSTEM and local Administrators
    /// can read/write them.  Removes inherited ACEs and any other user accounts.
    /// </summary>
    private static void HardenDataFilePermissions(string directory)
    {
        string[] sensitiveFiles = { "secure.dat", "queue.db", "enroll_bootstrap.txt" };
        foreach (string filename in sensitiveFiles)
        {
            string filePath = Path.Combine(directory, filename);
            if (!File.Exists(filePath)) continue;

            try
            {
                // icacls: reset to no-inheritance, grant only SYSTEM+Administrators full control
                string args = $"\"{filePath}\" /inheritance:r /grant:r *S-1-5-18:(F) /grant:r *S-1-5-32-544:(F)";
                var psi = new ProcessStartInfo("icacls.exe", args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using var proc = Process.Start(psi)!;
                proc.WaitForExit();
                string result = proc.StandardOutput.ReadToEnd().Trim();
                if (proc.ExitCode == 0)
                    Console.WriteLine($"  ACL hardened: {filename}");
                else
                    Console.Error.WriteLine($"  ACL hardening failed for {filename}: {result}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  Could not harden {filename}: {ex.Message}");
            }
        }
    }

    private static void RunSc(string arguments)
    {
        var psi = new ProcessStartInfo("sc.exe", arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi);
        if (proc == null) throw new InvalidOperationException("Failed to start sc.exe");

        string output = proc.StandardOutput.ReadToEnd();
        string error = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (!string.IsNullOrWhiteSpace(output)) Console.WriteLine(output.Trim());
        if (!string.IsNullOrWhiteSpace(error)) Console.Error.WriteLine(error.Trim());

        if (proc.ExitCode != 0)
            Console.Error.WriteLine($"sc.exe exited with code {proc.ExitCode}");
    }
}
