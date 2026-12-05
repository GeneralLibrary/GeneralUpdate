using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Abstractions.Models;
using GeneralUpdate.Drivelution.Core.Pipeline;
using Moq;

namespace DrivelutionTest.Pipeline;

/// <summary>
/// The automatic rollback runs whenever an update fails after its install step began: the step
/// returned Fail, it threw, or it was cut short by the timeout or by a cancellation.
/// </summary>
public class AutomaticRollbackTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"drivelution_rollback_{Guid.NewGuid():N}");
    private readonly string _driverFile;
    private readonly Mock<IDriverValidator> _validator = new();
    private readonly Mock<IDriverBackup> _backup = new();

    public AutomaticRollbackTests()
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

    [Theory]
    [InlineData("fail")] // the verify step returns Fail (strict mode)
    [InlineData("throw")] // the install step throws, as a failed pnputil or dpkg does
    [InlineData("timeout")] // the overall timeout cuts the install short
    [InlineData("cancel")] // the caller cancels while the install runs
    public async Task UpdateAsync_FailureAfterTheInstallBegan_RollsBackFromTheBackup(string failure)
    {
        var options = new DrivelutionOptions
        {
            DefaultBackupPath = Path.Combine(_root, "backups"),
            DefaultTimeoutSeconds = failure == "timeout" ? 1 : 60
        };
        var updater = new RecordingUpdater(_validator.Object, _backup.Object, options, failure);
        var strategy = new UpdateStrategy { RestartMode = RestartMode.None, FailOnVerificationFailure = failure == "fail" };
        using var cancellation = new CancellationTokenSource();

        var running = updater.UpdateAsync(CreateDriver(), strategy, cancellationToken: cancellation.Token);
        if (failure == "cancel")
        {
            await updater.InstallEntered.Task;
            cancellation.Cancel();
        }

        var result = await running;

        Assert.False(result.Success);
        Assert.True(result.RolledBack);
        Assert.Equal(result.BackupPath, Assert.Single(updater.RollbackCalls));
        Assert.Contains(result.StepLogs, line => line.EndsWith("Rollback completed"));

        // What broke is still what the result reports.
        switch (failure)
        {
            case "fail":
                Assert.Equal(UpdateStatus.RolledBack, result.Status);
                Assert.Equal("ERR_PIPELINE", result.Error?.Code);
                break;
            case "throw":
                Assert.Equal(UpdateStatus.Failed, result.Status);
                Assert.Equal("ERR_INSTALL", result.Error?.Code);
                break;
            case "timeout":
                Assert.Equal(UpdateStatus.Failed, result.Status);
                Assert.Equal(ErrorType.Timeout, result.Error?.Type);
                break;
            case "cancel":
                Assert.Equal(UpdateStatus.Cancelled, result.Status);
                Assert.Equal(ErrorType.UserCancelled, result.Error?.Type);
                break;
        }
    }

    [Fact]
    public async Task UpdateAsync_FailureWithoutABackup_DoesNotAttemptARollback()
    {
        // RequireBackup is off: there is nothing to roll back to.
        var options = new DrivelutionOptions { DefaultBackupPath = Path.Combine(_root, "backups"), DefaultTimeoutSeconds = 60 };
        var updater = new RecordingUpdater(_validator.Object, _backup.Object, options, "throw");

        var result = await updater.UpdateAsync(
            CreateDriver(), new UpdateStrategy { RestartMode = RestartMode.None, RequireBackup = false });

        Assert.False(result.Success);
        Assert.False(result.RolledBack);
        Assert.Empty(updater.RollbackCalls);
    }

    [Fact]
    public async Task UpdateAsync_FailureBeforeTheInstallBegan_DoesNotAttemptARollback()
    {
        // The hash check fails: the update never reached its install step, so nothing was changed.
        var options = new DrivelutionOptions { DefaultBackupPath = Path.Combine(_root, "backups"), DefaultTimeoutSeconds = 60 };
        _validator.Setup(v => v.ValidateIntegrityAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var updater = new RecordingUpdater(_validator.Object, _backup.Object, options, "throw");
        var driver = CreateDriver();
        driver.Hash = "abc123"; // an expected hash is what makes the integrity check run

        var result = await updater.UpdateAsync(
            driver, new UpdateStrategy { RestartMode = RestartMode.None, FailOnVerificationFailure = true });

        Assert.False(result.Success);
        Assert.False(result.RolledBack);
        Assert.Empty(updater.RollbackCalls);
    }

    [Fact]
    public async Task UpdateAsync_DryRun_NeverRollsBack()
    {
        var options = new DrivelutionOptions { DefaultBackupPath = Path.Combine(_root, "backups"), DefaultTimeoutSeconds = 60 };
        var updater = new RecordingUpdater(_validator.Object, _backup.Object, options, "fail");

        var result = await updater.UpdateAsync(
            CreateDriver(), new UpdateStrategy { RestartMode = RestartMode.None, DryRun = true, FailOnVerificationFailure = true });

        Assert.True(result.Success); // in a dry run nothing is verified against the system, let alone installed
        Assert.False(result.RolledBack);
        Assert.Empty(updater.RollbackCalls);
    }

    [Fact]
    public async Task UpdateAsync_RollbackThatFails_IsReported_AndDoesNotHideTheFailure()
    {
        var options = new DrivelutionOptions { DefaultBackupPath = Path.Combine(_root, "backups"), DefaultTimeoutSeconds = 60 };
        var updater = new RecordingUpdater(_validator.Object, _backup.Object, options, "throw") { RollbackSucceeds = false };

        var result = await updater.UpdateAsync(CreateDriver(), new UpdateStrategy { RestartMode = RestartMode.None });

        Assert.False(result.RolledBack);
        Assert.Contains(result.StepLogs, line => line.EndsWith("Rollback failed"));
        Assert.Equal("ERR_INSTALL", result.Error?.Code);
    }

    [Fact]
    public async Task UpdateAsync_RollbackThatThrows_IsReported_AndDoesNotHideTheFailure()
    {
        var options = new DrivelutionOptions { DefaultBackupPath = Path.Combine(_root, "backups"), DefaultTimeoutSeconds = 60 };
        var updater = new RecordingUpdater(_validator.Object, _backup.Object, options, "throw") { RollbackThrows = true };

        var result = await updater.UpdateAsync(CreateDriver(), new UpdateStrategy { RestartMode = RestartMode.None });

        Assert.False(result.Success);
        Assert.False(result.RolledBack);
        Assert.Contains(result.StepLogs, line => line.EndsWith("Rollback failed"));
        Assert.Equal("ERR_INSTALL", result.Error?.Code);
    }

    private DriverInfo CreateDriver() => new()
    {
        Name = "driver", Version = "2.0.0", FilePath = _driverFile, TargetOS = "Windows", Architecture = "x64"
    };

    /// <summary>
    /// An updater that fails in the way a test asks, and records the rollbacks it is asked to do.
    /// </summary>
    private sealed class RecordingUpdater : BaseDriverUpdater
    {
        private readonly string _failure;

        public RecordingUpdater(IDriverValidator validator, IDriverBackup backup, DrivelutionOptions options, string failure)
            : base(validator, backup, options)
        {
            _failure = failure;
        }

        public List<string> RollbackCalls { get; } = new();

        public bool RollbackSucceeds { get; init; } = true;

        public bool RollbackThrows { get; init; }

        public TaskCompletionSource InstallEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task InstallCoreAsync(PipelineContext context, CancellationToken cancellationToken)
        {
            switch (_failure)
            {
                case "throw":
                    throw new DriverInstallationException("PnPUtil failed with exit code 259", canRetry: false);
                case "timeout":
                case "cancel":
                    // Runs until the overall timeout or the caller's cancellation stops it.
                    InstallEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    break;
            }
        }

        protected override Task<bool> VerifyInstallationAsync(PipelineContext context, CancellationToken cancellationToken)
            => Task.FromResult(_failure != "fail");

        public override Task<bool> RollbackAsync(string backupPath, CancellationToken cancellationToken = default)
        {
            RollbackCalls.Add(backupPath);
            if (RollbackThrows)
                throw new DriverRollbackException("simulated: the rollback itself failed");
            return Task.FromResult(RollbackSucceeds);
        }

        public override Task<List<InstalledDriverInfo>> GetInstalledDriversAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<InstalledDriverInfo>());
    }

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
