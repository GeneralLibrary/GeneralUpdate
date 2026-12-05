using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Abstractions.Models;
using GeneralUpdate.Drivelution.Core.Pipeline;
using GeneralUpdate.Drivelution.Core.Utilities;
using Moq;

namespace DrivelutionTest.Pipeline;

/// <summary>
/// Retention deletes old backups — but never one that a running update may still roll back to.
/// </summary>
public class BackupRetentionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"drivelution_retention_{Guid.NewGuid():N}");
    private readonly Mock<IDriverValidator> _validator = new();
    private readonly Mock<IDriverBackup> _backup = new();
    private readonly string _driverFile;

    public BackupRetentionTests()
    {
        Directory.CreateDirectory(_root);
        _driverFile = Path.Combine(_root, "driver.package");
        File.WriteAllText(_driverFile, "driver");

        _validator.Setup(v => v.ValidateIntegrityAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _validator.Setup(v => v.ValidateSignatureAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _validator.Setup(v => v.ValidateCompatibilityAsync(It.IsAny<DriverInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _backup.Setup(b => b.BackupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    #region Backup manifest store

    [Fact]
    public void Purge_LeavesAPinnedBackupAlone_UntilItIsReleased()
    {
        var backups = Path.Combine(_root, "backups");
        var oldest = SaveBackup(backups, "oldest", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var middle = SaveBackup(backups, "middle", new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var newest = SaveBackup(backups, "newest", new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc));

        using (BackupManifestStore.Pin(oldest))
        {
            // Keep one: the oldest is past its turn, but an update is still using it.
            Assert.Equal(1, BackupManifestStore.Purge(backups, keep: 1));
            Assert.True(Directory.Exists(oldest));
            Assert.False(Directory.Exists(middle));
            Assert.True(Directory.Exists(newest));
        }

        Assert.False(BackupManifestStore.IsPinned(oldest));
        Assert.Equal(1, BackupManifestStore.Purge(backups, keep: 1));
        Assert.False(Directory.Exists(oldest));
        Assert.True(Directory.Exists(newest));
    }

    [Fact]
    public void Pin_RecognizesOtherSpellingsOfTheDirectory_AndCountsItsHolders()
    {
        var backup = SaveBackup(Path.Combine(_root, "backups"), "one", DateTime.UtcNow);

        // Relative, with a "." segment and a trailing separator — and on Windows, another case.
        var otherSpelling = Path.Combine(Path.GetRelativePath(Environment.CurrentDirectory, backup), ".")
                            + Path.DirectorySeparatorChar;
        if (OperatingSystem.IsWindows())
            otherSpelling = otherSpelling.ToUpperInvariant();

        var first = BackupManifestStore.Pin(backup);
        var second = BackupManifestStore.Pin(otherSpelling);

        Assert.True(BackupManifestStore.IsPinned(backup));
        second.Dispose();
        Assert.True(BackupManifestStore.IsPinned(otherSpelling)); // one holder is left
        first.Dispose();
        first.Dispose(); // releasing twice is harmless
        Assert.False(BackupManifestStore.IsPinned(backup));
    }

    private static string SaveBackup(string root, string name, DateTime createdAtUtc)
    {
        var directory = Path.Combine(root, name);
        BackupManifestStore.Save(new BackupManifest { DriverName = name, CreatedAtUtc = createdAtUtc }, directory);
        return directory;
    }

    #endregion

    #region Pipeline

    [Fact]
    public async Task UpdateAsync_AnotherUpdateFinishesFirst_KeepsTheBackupOfTheRunningOne()
    {
        // Two updates share a backup root and keep a single backup. The second one finishes first
        // and purges — the first is still installing and its rollback needs its backup.
        var backupRoot = Path.Combine(_root, "backups");
        var options = new DrivelutionOptions
        {
            DefaultBackupPath = backupRoot, BackupsToKeep = 1, AutoCleanupBackups = true, DefaultTimeoutSeconds = 60
        };
        var slow = new BlockingUpdater(_validator.Object, _backup.Object, options, holdInstall: true, failVerification: true);
        var fast = new BlockingUpdater(_validator.Object, _backup.Object, options);
        var strategy = new UpdateStrategy { RestartMode = RestartMode.None, FailOnVerificationFailure = true };

        var running = slow.UpdateAsync(CreateDriver("slow"), strategy);
        await slow.InstallEntered.Task; // the slow update has made its backup by now

        var finished = await fast.UpdateAsync(CreateDriver("fast"), new UpdateStrategy { RestartMode = RestartMode.None });

        Assert.True(finished.Success, string.Join(Environment.NewLine, finished.StepLogs));
        Assert.NotNull(finished.BackupPath);
        var slowBackup = Directory.GetDirectories(backupRoot).Single(directory => directory != finished.BackupPath);
        Assert.True(Directory.Exists(slowBackup));

        slow.ReleaseInstall.TrySetResult(); // the slow update now fails its verification and rolls back

        var slowResult = await running;

        Assert.True(slowResult.RolledBack);
        Assert.Equal(UpdateStatus.RolledBack, slowResult.Status);

        // With nothing using it any more, the next purge takes it.
        Assert.Equal(1, await fast.PurgeBackupsAsync(keep: 1));
        Assert.False(Directory.Exists(slowBackup));
    }

    [Fact]
    public async Task UpdateAsync_HoldsTheBackupOnlyWhileItRuns()
    {
        var backupRoot = Path.Combine(_root, "backups");
        var options = new DrivelutionOptions { DefaultBackupPath = backupRoot, DefaultTimeoutSeconds = 60 };
        var updater = new BlockingUpdater(_validator.Object, _backup.Object, options);

        var result = await updater.UpdateAsync(CreateDriver("driver"), new UpdateStrategy { RestartMode = RestartMode.None });

        Assert.True(result.Success, string.Join(Environment.NewLine, result.StepLogs));
        Assert.True(updater.BackupWasPinnedDuringInstall);
        Assert.False(BackupManifestStore.IsPinned(result.BackupPath!));
    }

    [Fact]
    public async Task UpdateAsync_RolledBackUpdate_ReleasesItsBackupToo()
    {
        var backupRoot = Path.Combine(_root, "backups");
        var options = new DrivelutionOptions { DefaultBackupPath = backupRoot, DefaultTimeoutSeconds = 60, AutoCleanupBackups = false };
        var updater = new BlockingUpdater(_validator.Object, _backup.Object, options, holdInstall: true, failVerification: true);

        var running = updater.UpdateAsync(CreateDriver("driver"),
            new UpdateStrategy { RestartMode = RestartMode.None, FailOnVerificationFailure = true });
        await updater.InstallEntered.Task;
        var backupPath = Directory.GetDirectories(backupRoot).Single();
        Assert.True(BackupManifestStore.IsPinned(backupPath));

        updater.ReleaseInstall.TrySetResult();
        var result = await running;

        Assert.True(result.RolledBack);
        Assert.False(BackupManifestStore.IsPinned(backupPath));
    }

    private DriverInfo CreateDriver(string name) => new()
    {
        Name = name, Version = "1.0.0", FilePath = _driverFile, TargetOS = "Windows", Architecture = "x64"
    };

    /// <summary>
    /// An updater whose install step can be held back, to keep an update "running" for as long
    /// as a test needs, and whose verification can be made to fail.
    /// </summary>
    private sealed class BlockingUpdater : BaseDriverUpdater
    {
        private readonly bool _holdInstall;
        private readonly bool _failVerification;

        public BlockingUpdater(
            IDriverValidator validator, IDriverBackup backup, DrivelutionOptions options,
            bool holdInstall = false, bool failVerification = false)
            : base(validator, backup, options)
        {
            _holdInstall = holdInstall;
            _failVerification = failVerification;
        }

        public TaskCompletionSource InstallEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseInstall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool BackupWasPinnedDuringInstall { get; private set; }

        protected override async Task InstallCoreAsync(PipelineContext context, CancellationToken cancellationToken)
        {
            BackupWasPinnedDuringInstall = context.Result.BackupPath is { } path && BackupManifestStore.IsPinned(path);
            if (!_holdInstall)
                return;

            InstallEntered.TrySetResult();
            await ReleaseInstall.Task.WaitAsync(cancellationToken);
        }

        protected override Task<bool> VerifyInstallationAsync(PipelineContext context, CancellationToken cancellationToken)
            => Task.FromResult(!_failVerification);

        public override Task<List<InstalledDriverInfo>> GetInstalledDriversAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<InstalledDriverInfo>());
    }

    #endregion

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best effort
        }
    }
}
