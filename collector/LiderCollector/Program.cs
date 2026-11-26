using LiderCollector;
using LiderCollector.Core;
using LiderCollector.Enrollment;
using Serilog;
using Serilog.Events;

// ── Path constants ────────────────────────────────────────────────────────────
// binPath  : install directory (service executables — wiped on MajorUpgrade)
// dataPath : %ProgramData%\LiderCollector\ (config, keys, queue — preserved on upgrade)
string binPath  = AppContext.BaseDirectory;
string dataPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
    "LiderCollector");

// The per-user helper (--user-agent) runs as the signed-in user: it must neither need nor use the protected data folder (it only talks to the service through a pipe).
bool userAgent = args.Length >= 1 && args[0].Equals("--user-agent", StringComparison.OrdinalIgnoreCase);
DataDirectorySecurity.Result? hardening = null;
if (!userAgent)
{
    Directory.CreateDirectory(dataPath); // ensure data dir exists before first log write
    // The service (SYSTEM) locks the folder down to SYSTEM + Administrators BEFORE anything in it is read or written.
    using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
    if (args.Length == 0 && me.IsSystem) hardening = DataDirectorySecurity.Harden(dataPath, owner: DataDirectorySecurity.Administrators);
}

// ── Bootstrap logger (before DI) ─────────────────────────────────────────────
var logConfig = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console();
if (!userAgent)
    logConfig = logConfig.WriteTo.File(
        Path.Combine(dataPath, "logs", "collector-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}");
Log.Logger = logConfig.CreateBootstrapLogger();

try
{
    Log.Information("Lider IT ONE Collector v{Version} starting...", AppVersion.Current);
    if (hardening is { } h)
    {
        if (h.WasExposed) Log.Warning("The data folder was open to other users and has been locked to SYSTEM and Administrators ({Items} items reset, {Links} links removed, updates folder removed: {Updates}, set aside: {Quarantined}).",
            h.ItemsReset, h.LinksRemoved, h.UpdatesRemoved, string.Join(", ", h.Quarantined));
        if (!h.Clean) Log.Error("Securing the data folder was incomplete: {Errors}", string.Join(" | ", h.Errors.Take(5)));
    }

    // "--apply-update <plan>": the self-update worker (a COPY of this exe, started by the service). Offline; never contacts the server.
    if (args.Length >= 2 && args[0].Equals("--apply-update", StringComparison.OrdinalIgnoreCase))
    {
        Environment.ExitCode = await LiderCollector.Update.UpdateRunner.RunAsync(args[1]);
        SecureDataAfterUpdate(dataPath);   // a rollback to an older installer re-opens the folder: close it again
        return;
    }

    // "--update-watchdog <dataDir>": recovery after an update whose updater died (scheduled task, or started by the service at boot)
    if (args.Length >= 2 && args[0].Equals("--update-watchdog", StringComparison.OrdinalIgnoreCase))
    {
        Environment.ExitCode = await LiderCollector.Update.UpdateRunner.RunWatchdogAsync(args[1]);
        SecureDataAfterUpdate(dataPath);
        return;
    }

    // "--user-agent <servicePid> <sampleSeconds>": the application-usage helper, started by the service INSIDE a user session (a service cannot see any desktop). Metadata only; exits when the service is gone.
    if (args.Length >= 1 && args[0].Equals("--user-agent", StringComparison.OrdinalIgnoreCase))
    {
        int pid = args.Length > 1 && int.TryParse(args[1], out var p1) ? p1 : 0, every = args.Length > 2 && int.TryParse(args[2], out var p2) ? p2 : 5;
        Environment.ExitCode = await LiderCollector.Dlp.AppUsageAgent.RunAsync(every, pid, CancellationToken.None);
        return;
    }

    // "diag": inspect this machine's inventory without starting the service or contacting the server
    if (args.Length > 0 && args[0].Equals("diag", StringComparison.OrdinalIgnoreCase))
    {
        Environment.ExitCode = await Diagnostics.RunAsync(args);
        return;
    }

    IHost host = Host.CreateDefaultBuilder(args)
        .UseWindowsService(options =>
        {
            options.ServiceName = "LiderITONECollector";
        })
        .UseSerilog((ctx, services, cfg) => cfg
            .ReadFrom.Configuration(ctx.Configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .WriteTo.Console()
            .WriteTo.File(
                Path.Combine(dataPath, "logs", "collector-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}"))
        .ConfigureServices((ctx, services) =>
        {
            // ── Core singletons ──────────────────────────────────────────────
            // All file paths use dataPath so they survive MajorUpgrade
            services.AddSingleton<CollectorConfig>(sp =>
            {
                var cfg = CollectorConfig.Load(Path.Combine(dataPath, "collector.json"));
                cfg.DataPath = dataPath; // runtime-only: for update trigger file path
                cfg.AgentVersion = AppVersion.Current; // never trust the persisted value after an upgrade
                cfg.DeltaSyncPolicy = PolicyOverrides.ReadDeltaSync(); // GPO (ADMX "Delta synchronisation"), runtime-only
                return cfg;
            });

            services.AddSingleton<SecureStorage>(sp =>
                new SecureStorage(Path.Combine(dataPath, "secure.dat")));

            services.AddSingleton<LocalQueue>(sp =>
                new LocalQueue(Path.Combine(dataPath, "queue.db")));

            services.AddSingleton<DeviceIdentity>();
            services.AddSingleton<ApiClient>();

            // Bootstrap enrollment reads enrollment.json from dataPath
            services.AddSingleton<BootstrapEnrollment>(sp =>
                new BootstrapEnrollment(
                    dataPath,
                    sp.GetRequiredService<ILogger<BootstrapEnrollment>>()));

            // Main worker
            services.AddHostedService<CollectorWorker>();
        })
        .Build();

    // ── CLI: install / uninstall (runs as administrator, not as the service) ──
    if (args.Length > 0)
    {
        string cmd = args[0].ToLowerInvariant();
        if (cmd == "install" || cmd == "uninstall")
        {
            ServiceInstaller.Run(args);
            return;
        }
    }

    await host.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Collector terminated unexpectedly");
    throw;
}
finally
{
    Log.CloseAndFlush();
}

// Local helper of the top-level program: after an update / rollback run, lock the data folder again (SYSTEM only).
static void SecureDataAfterUpdate(string dataPath)
{
    try
    {
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!me.IsSystem) return;
        var r = DataDirectorySecurity.Harden(dataPath, owner: DataDirectorySecurity.Administrators);
        if (!r.Clean) Log.Error("Securing the data folder after the update was incomplete: {Errors}", string.Join(" | ", r.Errors.Take(5)));
    }
    catch (Exception ex) { Log.Error(ex, "Could not secure the data folder after the update"); }
}
