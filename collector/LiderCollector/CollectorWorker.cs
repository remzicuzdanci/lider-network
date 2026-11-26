using LiderCollector.Core;
using LiderCollector.Enrollment;
using LiderCollector.Modules;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiderCollector;

/// <summary>
/// Main background worker.  Orchestrates:
///   • Enrollment (once, if not yet enrolled)
///   • Heartbeat every HeartbeatIntervalSeconds (default 60s)
///   • Inventory sync every InventorySyncIntervalSeconds (default 900s)
///   • Performance metrics every PerformanceIntervalSeconds (default 120s)
///   • Offline queue flush whenever connectivity is restored
/// </summary>
/// <summary>Raised when the transport policy forbids running; ends the Windows service with an error.</summary>
public sealed class TransportBlockedException : Exception
{
    public TransportBlockedException(string message) : base(message) { }
}

public sealed class CollectorWorker : BackgroundService
{
    private readonly CollectorConfig _config;
    private readonly SecureStorage _secure;
    private readonly LocalQueue _queue;
    private readonly QueueFlusher _flusher;
    private readonly QueueHealthTracker _queueHealth;
    private bool _serverBusyCycle;
    private readonly LiderCollector.Dlp.DlpCollector? _dlp;
    private readonly LiderCollector.Dlp.FileIndex _fileIndex = new();
    private readonly LiderCollector.Dlp.AppSampleBuffer _appSamples = new();
    private readonly LiderCollector.Dlp.ClipboardBuffer _clipSamples = new();
    private LiderCollector.Dlp.AppUsagePipeServer? _appPipe;
    private readonly LiderCollector.Dlp.SessionAgentLauncher _agentLauncher = new();
    private DateTime _nextAgentCheck = DateTime.MinValue;
    private readonly DeviceIdentity _identity;
    private readonly ApiClient _api;
    private readonly LiderCollector.Update.UpdateCoordinator _update;
    private readonly BootstrapEnrollment _bootstrap;
    private readonly ILogger<CollectorWorker> _log;

    private readonly IReadOnlyList<ICollectorModule> _modules;
    private readonly CollectorState _state;
    private readonly DeltaSync _delta = new();          // in-memory only: every service start begins with a complete inventory
    private readonly ModuleSchedule _schedule = new();      // per-module intervals; a module that is not due is not collected (absent from the cycle = delta sync leaves it alone)
    private volatile bool _rescheduleInventory;
    private InventoryDispatcher _dispatcher = null!;
    private const int ModuleTimeoutSeconds = 180;

    // Connectivity state tracking for offline queue management
    private bool _lastOnline = true;
    private int _consecutiveMissedHeartbeats = 0;
    // Auth failure tracking — count transient 401s without wiping credentials
    private int _consecutiveAuthFailures = 0;
    private const int AuthFailureWarningThreshold = 5;

    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public CollectorWorker(
        CollectorConfig config,
        SecureStorage secure,
        LocalQueue queue,
        DeviceIdentity identity,
        ApiClient api,
        BootstrapEnrollment bootstrap,
        ILogger<CollectorWorker> log,
        ILoggerFactory loggerFactory)
    {
        _config = config;
        _schedule.SetOverrides(config.ModuleIntervalSeconds);
        _secure = secure;
        _queue = queue;
        _flusher = new QueueFlusher(queue, SendQueuedItemAsync);
        _queueHealth = new QueueHealthTracker();
        api.QueueStatusProvider = () => QueueHealthTracker.ToPayload(_queueHealth.Snapshot(queue.Count(), queue.OldestCreated(), queue.SizeBytes()));
        // the last policy the server sent survives a restart; the DLP collector always exists, it just does nothing while the master switch is off
        LiderCollector.Dlp.DlpPolicy.Apply(config.Dlp, LiderCollector.Dlp.DlpPolicy.Load(config.DataPath));
        LiderCollector.Dlp.DlpPolicy.Live = config.Dlp;
        api.DlpStatusProvider = () => LiderCollector.Dlp.DlpPolicy.WithPolicyStatus(_dlp?.Status());
        _dlp = new LiderCollector.Dlp.DlpCollector(config.Dlp, new LiderCollector.Dlp.IDlpSource[] { new LiderCollector.Dlp.WindowsPrintSource(), new LiderCollector.Dlp.UsbSource(new LiderCollector.Dlp.WindowsUsbEnvironment(config.Dlp.Usb.FileEvents), host: Environment.MachineName, index: _fileIndex, user: () => LiderCollector.Dlp.SessionInfo.ActiveUser()), new LiderCollector.Dlp.FileActivitySource(new LiderCollector.Dlp.WindowsFileEnvironment(), _fileIndex, host: Environment.MachineName), new LiderCollector.Dlp.AppUsageSource(_appSamples, host: Environment.MachineName), new LiderCollector.Dlp.SensitiveSource(config.DataPath, host: Environment.MachineName), new LiderCollector.Dlp.RdpSessionSource(), new LiderCollector.Dlp.ClipboardSource(_clipSamples, host: Environment.MachineName) }, new LiderCollector.Dlp.FileDlpState(config.DataPath), (ev, ct) => api.SendDlpEventsAsync(ev, ct), queue, log);
        _identity = identity;
        _api = api;
        _update = new LiderCollector.Update.UpdateCoordinator(api, config.DataPath, log);
        _bootstrap = bootstrap;
        _log = log;

        _state = CollectorState.Load();

        _modules = new List<ICollectorModule>
        {
            new SystemInfoModule(loggerFactory.CreateLogger<SystemInfoModule>()),
            new NetworkModule(loggerFactory.CreateLogger<NetworkModule>()),
            new SoftwareModule(loggerFactory.CreateLogger<SoftwareModule>()),
            new PerformanceModule(loggerFactory.CreateLogger<PerformanceModule>()),
            new WindowsUpdateModule(loggerFactory.CreateLogger<WindowsUpdateModule>()),
            new ServicesModule(loggerFactory.CreateLogger<ServicesModule>()),
            new EventLogModule(loggerFactory.CreateLogger<EventLogModule>(), _state),
        };

        _dispatcher = new InventoryDispatcher(_delta, (payload, ct) => _api.SendInventoryDetailedAsync(payload, ct));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("CollectorWorker starting. Server={Server}", _config.ServerUrl);
        if (LiderCollector.Update.TestBuild.Is) _log.LogWarning("TEST-PKI BUILD: pinned to a throw-away test CA and a test server; not a production build.");

        // A machine upgraded in place by the MSI may carry a transport-policy.json (see TransportPolicy): consume it first.
        ApplyUpgradeTransportPolicy();

        // A rolled-out computer (rollout.json from the installation script): the service itself claims and waits for approval over its own pinned connection.
        try { await new RolloutEnrollment(_config, _secure, _api, _log).RunAsync(stoppingToken); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.LogError(ex, "Rollout enrolment failed; it is retried at the next start of the service"); }

        if (!TransportAllowed()) { FailLoud(_transportReason); return; }

        // ── Enrollment ─────────────────────────────────────────────────────────
        // Runs on first start and after server-driven re-enrollment (HeartbeatAsync 401).
        if (!_config.IsEnrolled || !_secure.Has("api_key"))
        {
            await EnrollWithRetryAsync(stoppingToken);
        }

        if (!_config.IsEnrolled)
        {
            _log.LogCritical("Enrollment failed. Cannot continue without a valid API key.");
            return;
        }

        // The server URL may have just been supplied by the bootstrap file: re-check transport security.
        if (!TransportAllowed()) { FailLoud(_transportReason); return; }

        // An https configuration never keeps the plain-HTTP permission behind (left over from a test / pilot setup): switch it off and save.
        if (TransportPolicy.DropUnneededAllowHttp(_config))
        {
            _config.Save();
            _log.LogInformation("allow_http was still set although the server address is https; it is now off.");
        }
        ClearFault();

        var identity = _identity.Collect();

        // how did the last self-update end? (written by the update worker before this service restarted)
        await _update.ReportPendingResultAsync(stoppingToken);

        // Flush any items queued during a previous offline session before starting the loop.
        if (_queue.QuarantinedFile is { } bad) { _log.LogError("The offline queue file was unreadable and was moved aside to {File}; a fresh queue was started.", bad); _queueHealth.RecordDropped(1, "queue_file_corrupt"); }
        long pending = _queue.Count();
        if (pending > 0)
        {
            _log.LogInformation("Startup: {Count} queued item(s) from prior offline session — flushing.", pending);
            await FlushQueueAsync(stoppingToken);
        }

        DateTime nextInventory = DateTime.UtcNow; // Run immediately on first start
        DateTime nextPerf     = DateTime.UtcNow;
        DateTime nextEventLog = DateTime.UtcNow;
        DateTime nextDlp = DateTime.UtcNow.AddSeconds(15);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // ── Re-enrollment check (after server-driven revocation) ──────
                if (!_config.IsEnrolled || !_secure.Has("api_key"))
                {
                    _log.LogInformation("Agent is not enrolled — running enrollment.");
                    await EnrollWithRetryAsync(stoppingToken);
                    if (!_config.IsEnrolled)
                    {
                        _log.LogWarning("Re-enrollment failed. Waiting before retry.");
                        await Task.Delay(TimeSpan.FromSeconds(_config.HeartbeatIntervalSeconds), stoppingToken);
                        continue;
                    }
                    // Update identity after re-enrollment
                    identity = _identity.Collect();
                }

                // ── Heartbeat ─────────────────────────────────────────────────
                var (heartbeatOk, pendingUpdate) = await HeartbeatAsync(identity, stoppingToken);

                if (heartbeatOk)
                {
                    _consecutiveMissedHeartbeats = 0;
                    _consecutiveAuthFailures = 0;
                    if (!_lastOnline)
                    {
                        _log.LogInformation("Connectivity restored. Flushing offline queue ({Count} items).",
                            _queue.Count());
                        await FlushQueueAsync(stoppingToken);
                    }
                    else if (_queue.Count() > 0) await FlushQueueAsync(stoppingToken);   // steady, paced drain of a backlog (no restart needed)
                    _lastOnline = true;

                    LiderCollector.Update.UpdateMarkers.WriteCheckinOk(_config.DataPath);   // the self-update health check looks for this
                    if (pendingUpdate != null)
                        _ = Task.Run(() => _update.TryUpdateAsync(stoppingToken), stoppingToken);   // never blocks the heartbeat loop
                }
                else
                {
                    // After explicit revocation, IsEnrolled is now false — go back to re-enrollment check
                    if (!_config.IsEnrolled) continue;

                    if (_serverBusyCycle) { _serverBusyCycle = false; }   // HTTP 429: neither online nor a miss
                    else
                    {
                        _consecutiveMissedHeartbeats++;
                        _lastOnline = false;
                        _log.LogWarning("Heartbeat missed. Consecutive misses: {Count}/{Threshold}",
                            _consecutiveMissedHeartbeats,
                            _config.OfflineThresholdMissedHeartbeats);
                    }
                }

                // ── Inventory sync ────────────────────────────────────────────
                if (_rescheduleInventory) { _rescheduleInventory = false; var soonest = DateTime.UtcNow.AddSeconds(_schedule.TickSeconds(_config.InventorySyncIntervalSeconds)); if (soonest < nextInventory) nextInventory = soonest; }
                if (DateTime.UtcNow >= nextInventory)
                {
                    await RunInventorySyncAsync(identity, stoppingToken);
                    nextInventory = DateTime.UtcNow.AddSeconds(_schedule.TickSeconds(_config.InventorySyncIntervalSeconds));   // wakes up as often as the shortest module interval
                }

                // ── Performance metrics ───────────────────────────────────────
                if (DateTime.UtcNow >= nextPerf)
                {
                    await RunPerformanceAsync(identity, stoppingToken);
                    nextPerf = DateTime.UtcNow.AddSeconds(_config.PerformanceIntervalSeconds);
                }

                // ── Event log (fast, incremental cycle) ───────────────────────
                if (DateTime.UtcNow >= nextEventLog)
                {
                    await RunEventLogAsync(identity, stoppingToken);
                    nextEventLog = DateTime.UtcNow.AddSeconds(_config.EventLogIntervalSeconds);
                }

                // DLP sources (print jobs now; USB / files next). Off unless dlp.enabled; metadata only; failures never stop the loop.
                if (DateTime.UtcNow >= _nextAgentCheck)
                {
                    // the helper that sees the user's desktop runs only while application-usage monitoring is switched on (never otherwise)
                    try { bool helperWanted = _config.Dlp.Enabled && (_config.Dlp.AppUsage.Enabled || _config.Dlp.Clipboard.Enabled); if (helperWanted) { _appPipe ??= new LiderCollector.Dlp.AppUsagePipeServer(_appSamples, null, _clipSamples, () => _config.Dlp.Enabled && _config.Dlp.AppUsage.Enabled, () => _config.Dlp.Enabled && _config.Dlp.Clipboard.Enabled); _appPipe.Start(); } _agentLauncher.Reconcile(helperWanted, _config.Dlp.AppUsage.SampleSeconds, _log); }
                    catch (Exception ex) { _log.LogWarning(ex, "Application-usage helper check failed (will retry)"); }
                    _nextAgentCheck = DateTime.UtcNow.AddSeconds(30);
                }
                if (_dlp != null && DateTime.UtcNow >= nextDlp)
                {
                    try { await _dlp.RunAsync(_lastOnline, stoppingToken); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { _log.LogWarning(ex, "DLP cycle failed (will retry)"); }
                    nextDlp = DateTime.UtcNow.AddSeconds(_config.Dlp.EffectivePollSeconds);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "CollectorWorker unhandled error in main loop");
            }

            // Tick at the finest-grained interval so no schedule is missed.
            int tickSeconds = Math.Min(
                _config.HeartbeatIntervalSeconds,
                _config.EventLogIntervalSeconds);
            await Task.Delay(
                TimeSpan.FromSeconds(tickSeconds),
                stoppingToken);
        }

        _log.LogInformation("CollectorWorker stopped.");
    }

    /// <summary>
    /// Plain HTTP is allowed only when AllowHttp is set (test environments; the server only stamps allow_http
    /// into an installer when it is itself configured for HTTP). Production installers are issued over HTTPS only.
    /// Checked at start AND after bootstrap enrollment, so a URL delivered by enrollment.json cannot bypass it.
    /// </summary>
    public const int TransportBlockedExitCode = 78; // EX_CONFIG
    private string _transportReason = string.Empty;

    private bool TransportAllowed()
    {
        // TEST-PKI build only: it may talk to the test server and nobody else (the production build always passes this check).
        if (!LiderCollector.Update.TestBuild.ServerAllowed(_config.ServerUrl))
        {
            _transportReason = "This is a TEST-PKI build: it only talks to its configured test server, never to any other server.";
            _log.LogCritical("{Reason} Refusing to send credentials or inventory. ServerUrl={Url}", _transportReason, _config.ServerUrl);
            return false;
        }
        // HTTPS always passes; plain HTTP needs allow_http=true AND a private-network test server (TransportPolicy).
        if (!TransportPolicy.IsAllowed(_config.ServerUrl, _config.AllowHttp, out _transportReason))
        {
            _log.LogCritical("{Reason} Refusing to send credentials or inventory. ServerUrl={Url}", _transportReason, _config.ServerUrl);
            return false;
        }
        if (TransportPolicy.IsHttp(_config.ServerUrl))
            _log.LogWarning("Running over plain HTTP (allow_http=true, private test server). Use HTTPS before any customer deployment.");
        return true;
    }

    /// <summary>Consumes transport-policy.json left by an MSI upgrade (strict conditions in TransportPolicy).</summary>
    private void ApplyUpgradeTransportPolicy()
    {
        try
        {
            TransportPolicy.TryApplyUpgradePolicy(
                _config.DataPath, _config, _secure.Has("api_key"), () => _identity.Collect().BiosUuid, _log);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Transport policy handling failed; keeping the existing configuration."); }
    }

    private string FaultFile => Path.Combine(_config.DataPath, "service-fault.json");

    private void ClearFault()
    {
        try { if (File.Exists(FaultFile)) File.Delete(FaultFile); } catch { /* informational only */ }
    }

    /// <summary>
    /// The agent cannot do its job (transport policy). Make that impossible to miss: log, drop a service-fault.json
    /// for the diagnostics, write a Windows Application event, and END the service with an error instead of sitting
    /// in "Running" doing nothing.
    /// </summary>
    private void FailLoud(string reason)
    {
        string msg = $"Lider IT ONE Collector {AppVersion.Current} cannot start: {reason} ServerUrl={_config.ServerUrl}. " +
                     "The service is stopping with an error. Fix the server address (use HTTPS) and start the service again.";
        _log.LogCritical("{Message}", msg);
        try
        {
            File.WriteAllText(FaultFile, JsonSerializer.Serialize(new
            {
                at = DateTime.UtcNow, version = AppVersion.Current, reason, server_url = _config.ServerUrl,
                allow_http = _config.AllowHttp,
            }));
        }
        catch { /* best effort */ }
        try
        {
            if (OperatingSystem.IsWindows())
            {
                const string source = "LiderITONECollector";
                if (!System.Diagnostics.EventLog.SourceExists(source)) System.Diagnostics.EventLog.CreateEventSource(source, "Application");
                System.Diagnostics.EventLog.WriteEntry(source, msg, System.Diagnostics.EventLogEntryType.Error, 4001);
            }
        }
        catch { /* best effort */ }
        // As a real Windows service: terminate with a non-zero exit code. The Service Control Manager then records
        // "terminated unexpectedly" (event 7034), shows the service as Stopped, and applies the recovery policy
        // (restart after 60 s), instead of leaving a "Running" service that does nothing.
        if (OperatingSystem.IsWindows() && Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService())
        {
            Serilog.Log.CloseAndFlush();
            Environment.Exit(TransportBlockedExitCode);
        }
        throw new TransportBlockedException(msg); // console / tests
    }

    // ── Enrollment ────────────────────────────────────────────────────────────

    private async Task EnrollWithRetryAsync(CancellationToken ct)
    {
        // 1. enrollment.json takes priority over any DPAPI-cached token.
        //    Rationale: if a previous enrollment attempt failed and the server rejected
        //    the token, the admin may have deployed a fresh enrollment.json.  Keeping the
        //    stale DPAPI token would prevent re-enrollment indefinitely.
        //    Token is NEVER logged — only server_url is logged by BootstrapEnrollment.
        var bootstrap = _bootstrap.TryRead();
        if (bootstrap != null)
        {
            // Override server URL from bootstrap if it differs (supports first-run from MSI / GPO)
            bool bootstrapIsHttp = bootstrap.ServerUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
            if (!LiderCollector.Update.TestBuild.ServerAllowed(bootstrap.ServerUrl))
            {
                _log.LogCritical("TEST-PKI build: the enrollment points to a server that is not on the test allow-list. Refusing to enroll. Url={Url}", bootstrap.ServerUrl);
                return;
            }
            if (bootstrapIsHttp && ((!bootstrap.AllowHttp && !_config.AllowHttp) || !TransportPolicy.IsPrivateHost(bootstrap.ServerUrl)))
            {
                _log.LogCritical("Bootstrap enrollment points to plain HTTP that is not an allowed private test server. Refusing to enroll. Url={Url}", bootstrap.ServerUrl);
                return;
            }
            if (!string.IsNullOrWhiteSpace(bootstrap.ServerUrl) &&
                (bootstrap.ServerUrl != _config.ServerUrl || (bootstrapIsHttp && !_config.AllowHttp)))
            {
                _log.LogInformation("Server URL updated from bootstrap enrollment. NewUrl={Url}", bootstrap.ServerUrl);
                _config.ServerUrl = bootstrap.ServerUrl;
                if (bootstrapIsHttp) _config.AllowHttp = true; // persisted, so the service also starts after a reboot
                _config.Save();
            }

            // Store new token in DPAPI, overwriting any stale previous token.
            // The bootstrap file is already deleted by TryRead().
            _secure.Set("enroll_token", bootstrap.EnrollmentToken);
        }

        string? enrollToken = _secure.Get("enroll_token");

        if (string.IsNullOrEmpty(enrollToken))
        {
            _log.LogCritical(
                "No enrollment token found. " +
                "Deploy enrollment.json to %ProgramData%\\LiderCollector\\ " +
                "or use the IT console to re-issue a bootstrap token.");
            return;
        }

        // 2. Clone / re-image detection (heuristic only — BIOS UUID alone is insufficient).
        //    Primary re-enrollment trigger is a 401 from the server (see HeartbeatAsync).
        //    Here we only log a warning; we do NOT auto-wipe CollectorId based on BIOS UUID
        //    because UUIDs can be non-unique across VMs, and a physical machine replacement
        //    intentionally reuses the same collector slot.
        var currentId = _identity.Collect();
        if (_config.IsEnrolled && !string.IsNullOrEmpty(_config.EnrolledBiosUuid) &&
            !string.IsNullOrEmpty(currentId.BiosUuid) &&
            _config.EnrolledBiosUuid != currentId.BiosUuid)
        {
            _log.LogWarning(
                "BIOS UUID mismatch: enrolled={Enrolled}, current={Current}. " +
                "This may indicate a cloned image, re-imaged machine, or VM UUID change. " +
                "If the server rejects this agent (401), re-enroll with a new enrollment.json.",
                _config.EnrolledBiosUuid, currentId.BiosUuid);
            // Update the stored UUID so we don't log this every startup.
            _config.EnrolledBiosUuid = currentId.BiosUuid;
            _config.Save();
        }

        // 3. Enroll with retry + exponential back-off
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            attempt++;
            _log.LogInformation("Enrollment attempt {N}...", attempt);
            try
            {
                var identity = _identity.Collect();
                var resp = await _api.EnrollAsync(enrollToken, identity, ct);
                if (resp?.ApiKey != null)
                {
                    _config.CollectorId          = resp.CollectorId;
                    _config.HeartbeatIntervalSeconds   = Math.Max(30, resp.SyncInterval > 0 ? 60 : 60);
                    _config.InventorySyncIntervalSeconds = resp.SyncInterval > 0 ? resp.SyncInterval : 900;
                    _config.EnrolledBiosUuid     = currentId.BiosUuid; // persist for clone detection
                    _config.Save();
                    _secure.Set("api_key", resp.ApiKey);
                    _secure.Delete("enroll_token"); // single-use — discard after successful enroll
                    _log.LogInformation("Enrolled successfully. CollectorId={Id}", _config.CollectorId);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Enrollment attempt {N} failed", attempt);
            }

            int backoff = Math.Min(attempt * 10, 120);
            _log.LogInformation("Retrying enrollment in {Sec}s...", backoff);
            await Task.Delay(TimeSpan.FromSeconds(backoff), ct);
        }
    }

    // ── Heartbeat ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Sends a heartbeat.
    /// Returns (true, pendingUpdate?) on success.
    /// Returns (false, null) on transient failure — credentials are NEVER wiped here.
    /// Only an explicit server revocation (HTTP 410, or 401+re_enroll_required) wipes
    /// credentials and sets IsEnrolled=false to trigger re-enrollment.
    /// </summary>
    private async Task<(bool Ok, PendingUpdateInfo? PendingUpdate)> HeartbeatAsync(
        DeviceIdentity.IdentityPayload identity, CancellationToken ct)
    {
        try
        {
            var (resp, status) = await _api.CheckinAsync(identity, ct);

            switch (status)
            {
                case ApiClient.HeartbeatStatus.Ok:
                    // Server can push interval updates
                    if (resp!.SyncInterval > 0 && resp.SyncInterval != _config.InventorySyncIntervalSeconds)
                    {
                        _config.InventorySyncIntervalSeconds = resp.SyncInterval;
                        _config.Save();
                    }
                    if (resp.ModuleIntervals != null && _schedule.SetOverrides(resp.ModuleIntervals))   // null = older server: keep what is configured
                    {
                        _config.ModuleIntervalSeconds = new Dictionary<string, int>(_schedule.Overrides);
                        _config.Save();
                        _rescheduleInventory = true;   // the loop re-evaluates its wake-up time at the next pass
                        _log.LogInformation("Module intervals updated by the server: {Count} override(s).", _schedule.Overrides.Count);
                    }
                    if (resp.Dlp != null) LiderCollector.Dlp.DlpPolicy.AppliedHash = LiderCollector.Dlp.DlpPolicy.SanitizeHash(resp.DlpHash);
                    if (resp.Dlp != null && LiderCollector.Dlp.DlpPolicy.Apply(_config.Dlp, resp.Dlp))
                    {
                        try { LiderCollector.Dlp.DlpPolicy.Save(_config.DataPath, resp.Dlp); } catch (Exception ex) { _log.LogWarning(ex, "Could not store the DLP policy"); }
                        _log.LogInformation("DLP policy updated by the server: enabled={On}, print={Print}, usb={Usb}.", _config.Dlp.Enabled, _config.Dlp.Print.Enabled, _config.Dlp.Usb.Enabled);
                    }
                    PendingUpdateInfo? update = null;
                    if (resp.UpdateAvailable && !string.IsNullOrEmpty(resp.ManifestVersion))
                        update = new PendingUpdateInfo(resp.ManifestVersion);
                    return (true, update);

                case ApiClient.HeartbeatStatus.ExplicitRevocation:
                    // Server has definitively revoked this agent — wipe credentials,
                    // trigger re-enrollment next iteration.
                    _log.LogWarning(
                        "Server has explicitly revoked this agent's API key. " +
                        "CollectorId={Id}. Clearing credentials — will re-enroll on next loop iteration.",
                        _config.CollectorId);
                    _secure.Delete("api_key");
                    _config.CollectorId = 0;
                    _config.EnrolledBiosUuid = null;
                    _config.Save();
                    _consecutiveAuthFailures = 0;
                    return (false, null);

                case ApiClient.HeartbeatStatus.ServerBusy:
                    // HTTP 429: the server answered, it is only rate limiting this address. Not an outage and not a missed heartbeat.
                    _log.LogInformation("Server busy (HTTP 429): the heartbeat is retried next cycle; not counted as missed.");
                    _serverBusyCycle = true;
                    return (false, null);

                case ApiClient.HeartbeatStatus.TransientFailure:
                default:
                    // Credentials are PRESERVED. A transient 401, network error, or 5xx
                    // must NOT trigger re-enrollment — it would destroy a valid enrollment
                    // due to a momentary server issue or misconfiguration.
                    _consecutiveAuthFailures++;
                    if (_consecutiveAuthFailures >= AuthFailureWarningThreshold)
                    {
                        _log.LogWarning(
                            "Heartbeat failed {Count} consecutive times. " +
                            "CollectorId={Id}. Credentials preserved — will NOT re-enroll until server confirms revocation.",
                            _consecutiveAuthFailures, _config.CollectorId);
                    }
                    return (false, null);
            }
        }
        catch { return (false, null); }
    }

    // Self-update: see Update/UpdateCoordinator.cs (manifest -> download -> signed-package checks -> updater process -> result report).

    private sealed record PendingUpdateInfo(string Version);

    // ── Inventory sync ────────────────────────────────────────────────────────

    private async Task RunInventorySyncAsync(DeviceIdentity.IdentityPayload identity, CancellationToken ct)
    {
        _log.LogInformation("Running inventory sync...");
        try
        {
            var data = new Dictionary<string, object?>();
            var status = new Dictionary<string, ModuleReport>();

            foreach (var module in _modules)
            {
                if (!IsModuleEnabled(module.Name)) { status[module.Name] = ModuleReport.ForDisabled(); continue; }   // say so: a switched-off module is neither missing nor failed
                if (module.Name != "event_log" && ModuleSchedule.Schedulable.Contains(module.Name) && !_schedule.IsDue(module.Name, _config.InventorySyncIntervalSeconds)) continue;   // not due: neither collected nor mentioned, the server keeps what it has
                _schedule.MarkRun(module.Name);
                // Event log runs on its own faster schedule (RunEventLogAsync).
                // Skip it here to avoid double-delivery during inventory.
                if (module.Name == "event_log") continue;
                var report = new ModuleReport();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var proc = System.Diagnostics.Process.GetCurrentProcess(); TimeSpan cpu0 = TimeSpan.Zero; long ws0 = 0;
                try { cpu0 = proc.TotalProcessorTime; ws0 = proc.WorkingSet64; } catch { }
                try
                {
                    // WMI calls are synchronous: run on the pool and bound the wait so one hung provider cannot stall the cycle.
                    var result = await Task.Run(() => module.RunAsync(ct), ct)
                                           .WaitAsync(TimeSpan.FromSeconds(ModuleTimeoutSeconds), ct);
                    if (result != null) data[module.Name] = result;

                    if (module is IReportingModule rm && rm.LastReport != null) report = rm.LastReport;
                    else if (result == null) { report.Status = ModuleReport.Failed; report.Error = "module returned no data"; }
                }
                catch (TimeoutException)
                {
                    report.Status = ModuleReport.Failed; report.Error = $"timed out after {ModuleTimeoutSeconds}s";
                    _log.LogWarning("Module {Name} timed out after {Sec}s", module.Name, ModuleTimeoutSeconds);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    report.Status = ModuleReport.Failed; report.Error = $"{ex.GetType().Name}: {ex.Message}";
                    _log.LogWarning(ex, "Module {Name} error", module.Name);
                }
                if (report.DurationMs == 0) report.DurationMs = (int)sw.ElapsedMilliseconds;
                try { proc.Refresh(); report.CpuMs = (int)Math.Max(0, (proc.TotalProcessorTime - cpu0).TotalMilliseconds); report.MemKb = (int)((proc.WorkingSet64 - ws0) / 1024); } catch { }
                status[module.Name] = report;
            }

            if (data.Count == 0 && status.Count == 0) return;   // no module was due in this tick: nothing to send (heartbeat still keeps the collector online)

            var collectedAt = DateTime.UtcNow;
            InventoryPayload Build(DeltaSync.Plan plan) => new InventoryPayload
            {
                CollectorId = _config.CollectorId,
                Hostname = identity.Hostname,
                Identifiers = BuildIdentifiersList(identity),
                CollectedAt = collectedAt,
                Modules = plan.Modules,
                ModuleStatus = status,
                AgentVersion = AppVersion.Current,
                PayloadVersion = 2,
                Sync = plan.IncludeSync ? plan.SyncBlock : null,
            };

            if (_lastOnline)
            {
                var outcome = await _dispatcher.RunAsync(data, p => Build(p), _config.EffectiveDeltaSync, _config.FullSyncIntervalSeconds, ct);
                if (!outcome.Delivered)
                {
                    _log.LogWarning("Inventory send failed — queuing a complete inventory for later.");
                    _queue.Enqueue("inventory", outcome.ToQueue!);
                    _state.Save(); // cursor committed when queued (at-least-once; server deduplicates)
                }
                else
                {
                    _state.Save(); // cursor committed after confirmed delivery
                    _log.LogInformation("Inventory sync sent ({Mode}, {Sent}/{Total} modules, {Requests} request(s)).",
                        outcome.WasDelta ? "delta" : "full", outcome.ModulesSent, data.Count, outcome.Requests);
                }
            }
            else
            {
                // offline: what is queued is always COMPLETE, and nothing is assumed about what the server holds afterwards
                _delta.Invalidate();
                _queue.Enqueue("inventory", Build(_delta.BuildFullPlan(data)));
                _state.Save(); // cursor committed when queued
                _log.LogInformation("Offline — inventory queued ({Count} in queue).", _queue.Count());
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.LogError(ex, "Inventory sync error"); }
    }

    // ── Performance metrics ───────────────────────────────────────────────────

    private async Task RunPerformanceAsync(DeviceIdentity.IdentityPayload identity, CancellationToken ct)
    {
        try
        {
            var perfModule = _modules.OfType<PerformanceModule>().FirstOrDefault();
            if (perfModule == null || !IsModuleEnabled("performance")) return;

            var result = await perfModule.RunAsync(ct);
            if (result == null) return;

            var payload = new
            {
                collector_id = _config.CollectorId,
                hostname = identity.Hostname,
                performance = result,
            };

            if (_lastOnline)
                await _api.SendEventsAsync(payload, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.LogWarning(ex, "Performance collection error"); }
    }

    // ── Event log (fast, incremental) ────────────────────────────────────────

    private async Task RunEventLogAsync(DeviceIdentity.IdentityPayload identity, CancellationToken ct)
    {
        try
        {
            var elModule = _modules.OfType<EventLogModule>().FirstOrDefault();
            if (elModule == null || !IsModuleEnabled("event_log")) return;

            var result = await elModule.RunAsync(ct);
            if (result == null) return;

            // Send as a minimal inventory payload carrying only the event_log module.
            // The server's CollectorInventoryController handles any subset of modules.
            var payload = new InventoryPayload
            {
                CollectorId = _config.CollectorId,
                Hostname    = identity.Hostname,
                Identifiers = BuildIdentifiersList(identity),
                CollectedAt = DateTime.UtcNow,
                Modules     = new Dictionary<string, object?> { ["event_log"] = result },
                // the stream's own health (per log): an unreadable log shows up as partial / failed instead of "no events"
                ModuleStatus = elModule.LastReport != null ? new Dictionary<string, ModuleReport> { ["event_log"] = elModule.LastReport } : null,
            };

            if (_lastOnline)
            {
                bool ok = await _api.SendInventoryAsync(payload, ct);
                if (!ok)
                {
                    _queue.Enqueue("inventory", payload);
                    _state.Save();
                }
                else
                {
                    _state.Save(); // cursor committed after confirmed delivery
                }
            }
            else
            {
                _queue.Enqueue("inventory", payload);
                _state.Save(); // cursor committed when queued (at-least-once)
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.LogWarning(ex, "Event log collection error"); }
    }

    // ── Offline queue flush ───────────────────────────────────────────────────

    private async Task FlushQueueAsync(CancellationToken ct)
    {
        _queueHealth.RecordDropped(_queue.PurgeExceeded(maxAttempts: 20), "failed_too_often");
        var (dropped, why) = _queue.EnforceLimits(_config.QueueMaxItems, _config.QueueMaxMegabytes * 1024L * 1024L, _config.QueueMaxAgeDays * 86400L);
        if (dropped > 0) { _queueHealth.RecordDropped(dropped, why ?? "limit"); _log.LogWarning("Offline queue limit reached ({Why}): {Count} oldest item(s) dropped.", why, dropped); }
        var st = await _flusher.FlushAsync(ct);   // paced (<= 30/min, <= 20 per call); HTTP 429 backs off instead of counting as a failure
        _queueHealth.Record(st);
        if (st.Delivered > 0) _log.LogInformation("Flushed {Count} queued items ({Left} left).", st.Delivered, _queue.Count());
        if (st.RateLimited) _log.LogInformation("The server is rate limiting this address; the queue resumes after {Until:HH:mm:ss} UTC.", _flusher.BackoffUntil);
    }

    private async Task<(SendOutcome, TimeSpan?)> SendQueuedItemAsync(LocalQueue.QueueItem item, CancellationToken ct)
    {
        object? parsed = JsonSerializer.Deserialize<object>(item.PayloadJson);
        if (parsed == null) return (SendOutcome.Ok, null);   // an empty payload is dropped (acknowledged), as before
        return await _api.SendQueuedAsync(item.Endpoint, parsed, ct);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private bool IsModuleEnabled(string name)
    {
        return name switch
        {
            "system"         => _config.Modules.System,
            "network"        => true, // always on — needed for identity
            "software"       => _config.Modules.Software,
            "performance"    => _config.Modules.Performance,
            "windows_update" => _config.Modules.WindowsUpdate,
            "event_log"      => _config.Modules.EventLog,
            "services"       => _config.Modules.Services,
            "hyperv"         => _config.Modules.HyperV,
            "vmware"         => _config.Modules.Vmware,
            _ => false,
        };
    }

    private static List<object> BuildIdentifiersList(DeviceIdentity.IdentityPayload id)
    {
        var list = new List<object>();
        if (id.BiosUuid != null) list.Add(new { type = "bios_uuid", value = id.BiosUuid });
        if (id.SerialNumber != null) list.Add(new { type = "serial", value = id.SerialNumber });
        if (id.WmiIdentifyingNumber != null) list.Add(new { type = "wmi_id", value = id.WmiIdentifyingNumber });
        foreach (var mac in id.MacAddresses) list.Add(new { type = "mac", value = mac });
        list.Add(new { type = "hostname", value = id.Hostname });
        // fqdn is not in device_identifiers.type ENUM — sent in system module data instead
        return list;
    }

    // ── Payload DTOs ──────────────────────────────────────────────────────────

    private sealed class InventoryPayload
    {
        [JsonPropertyName("collector_id")] public int CollectorId { get; set; }
        [JsonPropertyName("hostname")] public string? Hostname { get; set; }
        [JsonPropertyName("identifiers")] public List<object> Identifiers { get; set; } = new();
        [JsonPropertyName("collected_at")] public DateTime CollectedAt { get; set; }
        [JsonPropertyName("modules")] public Dictionary<string, object?> Modules { get; set; } = new();
        [JsonPropertyName("module_status")] public Dictionary<string, ModuleReport>? ModuleStatus { get; set; }
        [JsonPropertyName("agent_version")] public string? AgentVersion { get; set; }
        [JsonPropertyName("payload_version")] public int? PayloadVersion { get; set; }
        /// <summary>Delta-sync block (1.3.0). Null (omitted) for a plain 1.2.0-style payload.</summary>
        [JsonPropertyName("sync")] public object? Sync { get; set; }
    }
}
