using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Core;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Download;
using GeneralUpdate.Core.Event;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.Hooks;
using GeneralUpdate.Core.Ipc;
using GeneralUpdate.Core.StartupHealth;
using GeneralUpdate.Core.Strategy;
using GeneralUpdate.Core.Utilities;

namespace GeneralUpdate.Core.Scheduling;

/// <summary>
/// Orchestrates the client-side update lifecycle: startup recovery of interrupted updates,
/// the initial version check, optional background polling, the ready-to-install notification
/// with its install decision (immediately or at process exit), and the new version's health
/// confirmation after an update.
/// </summary>
/// <remarks>
/// The attempt journal (<see cref="DurableUpdateAttemptStore"/>) is the single source of
/// truth across processes; every transition the scheduler performs is a CAS on the journal,
/// so a second application instance can never double-install or double-rollback.
/// </remarks>
internal sealed class UpdateScheduler
{
    /// <summary>Lower bound for the effective poll interval, guarding against tight loops.</summary>
    internal static readonly TimeSpan MinimumPollInterval = TimeSpan.FromSeconds(30);

    /// <summary>How long the new version must survive before its update is confirmed automatically.</summary>
    internal static readonly TimeSpan HealthConfirmGracePeriod = TimeSpan.FromSeconds(30);

    /// <summary>Maximum wait for the launching application to exit before the updater proceeds.</summary>
    internal static readonly TimeSpan LauncherExitWait = TimeSpan.FromSeconds(60);

    private readonly ClientStrategy _strategy;
    private readonly UpdateContext _configInfo;
    private readonly TimeSpan? _pollInterval;
    private readonly TimeSpan _healthTimeout;
    private readonly bool _startupVerificationEnabled;
    private readonly IStartupHealthHooks? _healthHooks;
    private readonly CancellationToken _cancellationToken;
    private readonly DurableUpdateAttemptStore _journal;
    private readonly string _stateRoot;
    private readonly Diagnostics.DiagnosticUploader? _diagnosticUploader;

    private int _exitHookArmed;
    private int _installClaimed;
    private DurableUpdateAttemptRecord? _stagedRecord;
    private Guid _stagedAttemptId;

    public UpdateScheduler(
        ClientStrategy strategy,
        UpdateContext configInfo,
        TimeSpan? pollInterval,
        TimeSpan healthTimeout,
        bool startupVerificationEnabled,
        IStartupHealthHooks? healthHooks,
        CancellationToken cancellationToken,
        Diagnostics.DiagnosticUploader? diagnosticUploader = null)
    {
        _strategy = strategy ?? throw new ArgumentNullException(nameof(strategy));
        _configInfo = configInfo ?? throw new ArgumentNullException(nameof(configInfo));
        _pollInterval = pollInterval;
        _healthTimeout = healthTimeout;
        _startupVerificationEnabled = startupVerificationEnabled;
        _healthHooks = healthHooks;
        _cancellationToken = cancellationToken;
        _diagnosticUploader = diagnosticUploader;
        _journal = new DurableUpdateAttemptStore(configInfo.InstallPath);
        _stateRoot = UpdateStateDirectory.ForInstall(configInfo.InstallPath, configInfo.StateDirectory);
    }

    /// <summary>
    /// Runs the full client-side cycle: replay queued reports, flush pending diagnostic
    /// bundles, recover any interrupted update, then run the initial check. When a poll
    /// interval is configured, the poll loop continues in the background after
    /// <see cref="RunAsync"/> returns.
    /// </summary>
    public async Task RunAsync()
    {
        await ReplayReportsAsync().ConfigureAwait(false);
        FlushDiagnostics();
        if (!await RecoverOnStartupAsync().ConfigureAwait(false))
            return;

        await RunCheckCycleAsync().ConfigureAwait(false);

        if (_pollInterval.HasValue && !_cancellationToken.IsCancellationRequested)
            _ = Task.Run(() => PollLoopAsync(NormalizeInterval(_pollInterval.Value)));
    }

    /// <summary>
    /// Decision callback invoked by <see cref="ClientStrategy"/> after a check staged an
    /// update and raised <see cref="UpdateReadyEventArgs"/>. <paramref name="attemptId"/>
    /// identifies the ready attempt in the journal.
    /// </summary>
    internal Task HandleReadyNotificationAsync(UpdateReadyEventArgs args, Guid attemptId)
    {
        var record = SafeGetAttempt(attemptId);
        if (record == null)
        {
            GeneralTracer.Warn($"UpdateScheduler: ready attempt {attemptId:N} vanished from the journal; keeping exit-time install.");
            ArmExitHook(null, attemptId);
            return Task.CompletedTask;
        }

        if (args.InstallNow)
            BeginInstall(record);
        else
            ArmExitHook(record, attemptId);
        return Task.CompletedTask;
    }

    /// <summary>Replays the write-ahead report queue, when the active reporter uses one.</summary>
    internal async Task ReplayReportsAsync()
    {
        try
        {
            if (_strategy.Reporter is Download.Reporting.OutboxUpdateReporter outbox)
                await outbox.ReplayAsync(_cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateScheduler: report replay failed: {ex.Message}");
        }
    }

    // ══════════════════════════ Startup recovery ══════════════════════════

    /// <summary>
    /// Resumes or closes an interrupted update found in the journal. Returns <c>true</c>
    /// when a normal update check should run; <c>false</c> when the scheduler already
    /// handled the cycle (notification re-raised, verification running, or the process is
    /// exiting for an install or rollback).
    /// </summary>
    private async Task<bool> RecoverOnStartupAsync()
    {
        var record = _journal.FindActiveAttempt();
        if (record == null)
        {
            UpdateStateDirectory.CleanupStalePackages(_stateRoot);
            return true;
        }

        GeneralTracer.Info($"UpdateScheduler: recovering attempt {record.AttemptId:N} in phase {record.Phase} (target {record.TargetVersion}).");

        switch (record.Phase)
        {
            case UpdateAttemptPhase.Downloading:
                // The previous run died mid-download; nothing was installed — start over.
                Abandon(record);
                return true;

            case UpdateAttemptPhase.Ready:
                if (PackagesIntact(record))
                {
                    GeneralTracer.Info($"UpdateScheduler: attempt {record.AttemptId:N} is still ready; re-raising the ready notification.");
                    var args = new UpdateReadyEventArgs(record.TargetVersion ?? string.Empty, record.IsForcibly, _configInfo.UpdateLogUrl);
                    EventManager.Instance.Dispatch(this, args);
                    if (args.InstallNow)
                        BeginInstall(record);
                    else
                        ArmExitHook(record, record.AttemptId);
                    return false;
                }
                Abandon(record);
                return true;

            case UpdateAttemptPhase.Installing:
                if (ContractFileExists())
                {
                    // The updater never consumed the contract (it crashed or was never
                    // launched). Relaunch it and exit: the install is about to change the
                    // files this process runs from.
                    GeneralTracer.Info($"UpdateScheduler: attempt {record.AttemptId:N} was claimed but not completed; relaunching the updater.");
                    LaunchUpdaterSync();
                    RequestExit();
                    return false;
                }
                // The updater consumed the contract but never reached Verifying — the
                // staged version list is unrecoverable. Abandon and re-check; the next
                // check sees the update again (the manifest version never advanced).
                Abandon(record);
                return true;

            case UpdateAttemptPhase.Verifying:
                return await RecoverVerifyingAsync(record).ConfigureAwait(false);

            default:
                return true;
        }
    }

    private async Task<bool> RecoverVerifyingAsync(DurableUpdateAttemptRecord record)
    {
        if (!MatchesTargetVersion(record.TargetVersion))
        {
            // This process runs the pre-update version: the rollback already happened on
            // disk (or the new version never started). Close the attempt and continue.
            try
            {
                if (_journal.FinalizeRolledBack(record.AttemptId))
                    _journal.CleanupAttemptArtifacts(record);
            }
            catch (Exception ex)
            {
                GeneralTracer.Warn($"UpdateScheduler: failed to finalize rollback of attempt {record.AttemptId:N}: {ex.Message}");
            }
            return true;
        }

        if (DateTime.UtcNow >= record.VerificationDeadline)
        {
            // The new version failed to confirm its health in time — roll back through
            // the updater, which owns snapshot restoration.
            RequestRollback(record);
            return false;
        }

        await RunStartupVerificationAsync(record).ConfigureAwait(false);
        return false;
    }

    private async Task RunStartupVerificationAsync(DurableUpdateAttemptRecord record)
    {
        if (!_startupVerificationEnabled)
        {
            GeneralTracer.Info($"UpdateScheduler: startup verification is disabled; the host confirms attempt {record.AttemptId:N} via ConfirmHealthy().");
            return;
        }

        if (_healthHooks != null)
        {
            var ctx = new HookContext(_configInfo.UpdateAppName, _configInfo.InstallPath,
                _configInfo.ClientVersion, record.TargetVersion, AppType.Client);
            bool healthy;
            try
            {
                healthy = await _healthHooks.OnStartupSelfCheckAsync(ctx).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                GeneralTracer.Warn($"UpdateScheduler: startup self-check threw, treating the new version as unhealthy: {ex.Message}");
                healthy = false;
            }

            if (!healthy)
            {
                RequestRollback(record);
                return;
            }
            Confirm(record);
            return;
        }

        // No hooks registered: confirm automatically once the application survives the
        // grace period. A crash before the deadline leaves the attempt verifying; the
        // next startup either confirms or rolls back.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(HealthConfirmGracePeriod, _cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            Confirm(record);
        });
    }

    /// <summary>Confirms the verifying attempt as committed and removes its artifacts.</summary>
    private void Confirm(DurableUpdateAttemptRecord record)
    {
        try
        {
            var current = _journal.GetAttempt(record.AttemptId);
            if (current.Phase != UpdateAttemptPhase.Verifying) return;
            if (DateTime.UtcNow >= current.VerificationDeadline) return;
            if (_journal.MarkCommitted(record.AttemptId))
            {
                _journal.CleanupAttemptArtifacts(current);
                GeneralTracer.Info($"UpdateScheduler: attempt {record.AttemptId:N} committed after the new version stayed healthy.");
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateScheduler: failed to confirm attempt {record.AttemptId:N}: {ex.Message}");
        }
    }

    // ══════════════════════════ Install decision ══════════════════════════

    private void BeginInstall(DurableUpdateAttemptRecord record)
    {
        if (Interlocked.Exchange(ref _installClaimed, 1) == 1) return;

        bool claimed;
        try
        {
            claimed = _journal.ClaimInstalling(record.AttemptId, Process.GetCurrentProcess().Id);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateScheduler: install claim failed for attempt {record.AttemptId:N}: {ex.Message}");
            ArmExitHook(record, record.AttemptId);
            return;
        }

        if (!claimed)
        {
            // Another process already claimed the install — fall back to exit-time behaviour.
            ArmExitHook(record, record.AttemptId);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _strategy.LaunchPreparedUpdateAsync().ConfigureAwait(false);
                RequestExit();
            }
            catch (Exception ex)
            {
                GeneralTracer.Error("UpdateScheduler: failed to launch the updater for the immediate install.", ex);
                // Keep the attempt claimed: the staged install can still run through the
                // exit hook only after a re-claim, so record the failure and stay alive.
            }
        });
    }

    private void ArmExitHook(DurableUpdateAttemptRecord? record, Guid attemptId)
    {
        _stagedRecord = record;
        _stagedAttemptId = attemptId;
        if (Interlocked.Exchange(ref _exitHookArmed, 1) == 1) return;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        GeneralTracer.Info($"UpdateScheduler: update staged ({attemptId:N}); it installs when the application exits.");
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _installClaimed, 1) == 1) return;
        var attemptId = _stagedAttemptId;
        if (attemptId == Guid.Empty) return;
        try
        {
            if (!_journal.ClaimInstalling(attemptId, Process.GetCurrentProcess().Id)) return;
            _strategy.LaunchUpgradeProcessSync();
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("UpdateScheduler: failed to launch the updater on process exit.", ex);
        }
    }

    // ══════════════════════════ Rollback request ══════════════════════════

    /// <summary>Claims the fenced recovery and launches the updater, which restores the snapshot.</summary>
    private void RequestRollback(DurableUpdateAttemptRecord record)
    {
        try
        {
            _journal.ClaimRecovery(record.AttemptId, record.Fence);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateScheduler: could not claim rollback for attempt {record.AttemptId:N}: {ex.Message}");
            return;
        }
        LaunchUpdaterSync();
        RequestExit();
    }

    // ══════════════════════════ Check cycles ══════════════════════════

    private async Task RunCheckCycleAsync()
    {
        await ReplayReportsAsync().ConfigureAwait(false);
        FlushDiagnostics();
        _cancellationToken.ThrowIfCancellationRequested();
        await _strategy.ExecuteAsync().ConfigureAwait(false);
    }

    /// <summary>Uploads pending diagnostic bundles in the background — never blocks the check.</summary>
    private void FlushDiagnostics()
    {
        if (_diagnosticUploader == null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _diagnosticUploader.FlushAsync(_cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                GeneralTracer.Warn($"UpdateScheduler: diagnostic flush failed: {ex.Message}");
            }
        });
    }

    private async Task PollLoopAsync(TimeSpan interval)
    {
        GeneralTracer.Info($"UpdateScheduler: polling loop started (interval {interval}).");
        while (!_cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, _cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // Do not poll while an install is staged or in progress: the next process exit
            // applies it, and a new check would race with the updater.
            var active = _journal.FindActiveAttempt();
            if (active != null && active.Phase >= UpdateAttemptPhase.Ready)
                continue;

            try
            {
                await RunCheckCycleAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                GeneralTracer.Warn($"UpdateScheduler: poll cycle failed: {ex.Message}");
            }
        }
    }

    // ══════════════════════════ Helpers ══════════════════════════

    private void Abandon(DurableUpdateAttemptRecord record)
    {
        try
        {
            _journal.MarkFailed(record.AttemptId);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateScheduler: failed to mark attempt {record.AttemptId:N} as failed: {ex.Message}");
        }
        _journal.CleanupAttemptArtifacts(record);
    }

    private void LaunchUpdaterSync()
    {
        try
        {
            _strategy.LaunchUpgradeProcessSync();
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("UpdateScheduler: failed to launch the updater process.", ex);
        }
    }

    private void RequestExit()
    {
        GeneralTracer.Info("UpdateScheduler: requesting application exit so the update can proceed.");
        _ = GracefulExit.CurrentProcessAsync();
    }

    private DurableUpdateAttemptRecord? SafeGetAttempt(Guid attemptId)
    {
        try
        {
            return _journal.GetAttempt(attemptId);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateScheduler: failed to read attempt {attemptId:N}: {ex.Message}");
            return null;
        }
    }

    private bool PackagesIntact(DurableUpdateAttemptRecord record)
    {
        // Structural check only: content identity was verified at download time and the
        // updater re-verifies every hash before applying (chain→full fallback covers the rest).
        return !string.IsNullOrWhiteSpace(record.PackageDirectory) &&
               Directory.Exists(record.PackageDirectory) &&
               Directory.EnumerateFileSystemEntries(record.PackageDirectory).Any();
    }

    private static bool ContractFileExists()
        => File.Exists(EncryptedFileProcessContractProvider.GetDefaultFilePath());

    private bool MatchesTargetVersion(string? targetVersion)
    {
        if (string.IsNullOrEmpty(targetVersion)) return false;
        if (Semver.TryParse(_configInfo.ClientVersion, out var self) &&
            Semver.TryParse(targetVersion, out var target))
            return self >= target;
        return string.Equals(_configInfo.ClientVersion, targetVersion, StringComparison.OrdinalIgnoreCase);
    }

    private static TimeSpan NormalizeInterval(TimeSpan interval)
        => interval < MinimumPollInterval ? MinimumPollInterval : interval;
}
