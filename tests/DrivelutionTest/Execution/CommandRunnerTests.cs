using GeneralUpdate.Drivelution.Core.Execution;

namespace DrivelutionTest.Execution;

/// <summary>
/// Unit tests for <see cref="CommandRunner"/> following AAAT pattern.
/// Tests constructor, interface contract, RunOrThrowAsync behaviour, output capture, and preemption
/// by cancellation and by the per-command timeout. The commands run through the interpreter of the
/// platform (<see cref="TestShell"/>), so the tests pass on Windows and on Unix alike.
/// </summary>
public class CommandRunnerTests
{
    #region Constructor

    [Fact]
    public void Ctor_CreatesInstance()
    {
        var runner = new CommandRunner();
        Assert.NotNull(runner);
    }

    #endregion

    #region ICommandRunner contract

    [Fact]
    public void Implements_ICommandRunner()
    {
        var runner = new CommandRunner();
        Assert.IsAssignableFrom<ICommandRunner>(runner);
    }

    #endregion

    #region RunAsync — basic execution

    [Fact]
    public async Task RunAsync_SuccessfulCommand_ReturnsSuccessResult()
    {
        var runner = new CommandRunner();

        // Use a simple built-in command that always succeeds
        var result = await runner.RunAsync(TestShell.FileName, TestShell.Exit(0));

        Assert.NotNull(result);
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task RunAsync_FailingCommand_ReturnsNonZeroExitCode()
    {
        var runner = new CommandRunner();

        var result = await runner.RunAsync(TestShell.FileName, TestShell.Exit(42));

        Assert.NotNull(result);
        Assert.Equal(42, result.ExitCode);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task RunAsync_CapturesStandardOutput()
    {
        var runner = new CommandRunner();

        var result = await runner.RunAsync(TestShell.FileName, TestShell.Echo("HelloWorld"));

        Assert.Contains("HelloWorld", result.StandardOutput);
    }

    #endregion

    #region RunAsync — output capture

    [Fact]
    public async Task RunAsync_LargeOutput_IsCapturedCompletely()
    {
        // A long output must arrive whole, up to its last line.
        var runner = new CommandRunner();
        var fileName = $"gu-large-output-{Guid.NewGuid():N}.txt";
        File.WriteAllLines(fileName, Enumerable.Range(1, 50_000).Select(i => $"line {i}"));
        try
        {
            var result = await runner.RunAsync(TestShell.FileName, TestShell.PrintFileThen(fileName, "LAST-LINE"));

            Assert.Equal(0, result.ExitCode);
            var lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(50_001, lines.Length);
            Assert.Equal("line 1", lines[0].TrimEnd('\r'));
            Assert.Equal("line 50000", lines[49_999].TrimEnd('\r'));
            Assert.Equal("LAST-LINE", lines[50_000].TrimEnd('\r'));
        }
        finally
        {
            File.Delete(fileName);
        }
    }

    [Fact]
    public async Task RunAsync_OutputWrittenRightBeforeExit_IsCaptured()
    {
        var runner = new CommandRunner();

        var result = await runner.RunAsync(TestShell.FileName, TestShell.EchoJustBeforeExit(1, "LAST-LINE"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("LAST-LINE", result.StandardOutput.Trim());
    }

    #endregion

    #region RunOrThrowAsync

    [Fact]
    public async Task RunOrThrowAsync_SuccessfulCommand_ReturnsResult()
    {
        var runner = new CommandRunner();

        var result = await runner.RunOrThrowAsync(TestShell.FileName, TestShell.Exit(0));

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task RunOrThrowAsync_FailingCommand_ThrowsCommandExecutionException()
    {
        var runner = new CommandRunner();

        var ex = await Assert.ThrowsAsync<CommandExecutionException>(
            () => runner.RunOrThrowAsync(TestShell.FileName, TestShell.Exit(1)));

        Assert.Contains("failed with exit code 1", ex.Message);
        Assert.Equal(1, ex.ExitCode);
        Assert.True(ex.CanRetry);
    }

    #endregion

    #region RunAsync — cancellation

    [Fact]
    public async Task RunAsync_WithCancellation_PreemptsExecution()
    {
        var runner = new CommandRunner();
        using var cts = new CancellationTokenSource();

        // Cancel after a short delay so the process has time to start
        cts.CancelAfter(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.RunAsync(TestShell.FileName, TestShell.Sleep(10), cts.Token));
    }

    [Fact]
    public async Task RunAsync_CallerCancelsWhileTimeoutPending_ReportsCancellation()
    {
        // Both the caller and the timeout are armed: the caller's decision is the one to report.
        var runner = new CommandRunner();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.RunAsync(TestShell.FileName, TestShell.Sleep(10), cts.Token, TimeSpan.FromHours(1)));
    }

    #endregion

    #region RunAsync — per-command timeout

    [Fact]
    public async Task RunAsync_WithTimeout_KillsProcessAndThrowsTimeoutException()
    {
        var runner = new CommandRunner();

        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => runner.RunAsync(
                TestShell.FileName,
                TestShell.Sleep(10),
                CancellationToken.None,
                TimeSpan.FromMilliseconds(300)));

        Assert.Contains("timed out", ex.Message);
    }

    [Fact]
    public async Task RunAsync_WithTimeout_CompletesBeforeTimeout_ReturnsResult()
    {
        var runner = new CommandRunner();

        var result = await runner.RunAsync(
            TestShell.FileName,
            TestShell.Exit(0),
            CancellationToken.None,
            TimeSpan.FromSeconds(30));

        Assert.True(result.Success);
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, typeof(OperationCanceledException))]
    [InlineData(false, true, typeof(TimeoutException))]
    [InlineData(true, true, typeof(OperationCanceledException))]
    public void ThrowIfPreempted_ReportsTheCauseOfThePreemption(bool callerCancelled, bool timedOut, Type? expected)
    {
        // The kill callback can make the wait end in either direction — normally or with an
        // OperationCanceledException — so the outcome is decided by the token states alone, and
        // the caller's cancellation outranks the timeout.
        using var caller = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource();
        if (callerCancelled) caller.Cancel();
        if (timedOut) timeout.Cancel();

        Exception? actual = Record.Exception(() => CommandRunner.ThrowIfPreempted(
            caller.Token, timeout, "tool", TimeSpan.FromSeconds(3)));

        if (expected is null)
            Assert.Null(actual);
        else
            Assert.IsType(expected, actual);
    }

    [Fact]
    public void ThrowIfPreempted_WithoutTimeout_OnlyKnowsCallerCancellation()
    {
        Assert.Null(Record.Exception(() => CommandRunner.ThrowIfPreempted(CancellationToken.None, null, "tool", null)));

        using var caller = new CancellationTokenSource();
        caller.Cancel();

        Assert.IsType<OperationCanceledException>(
            Record.Exception(() => CommandRunner.ThrowIfPreempted(caller.Token, null, "tool", null)));
    }

    #endregion

    #region RunAsync — returns structured result

    [Fact]
    public async Task RunAsync_ResultProperties_ArePopulated()
    {
        var runner = new CommandRunner();

        var result = await runner.RunAsync(TestShell.FileName, TestShell.Echo("test-output"));

        Assert.NotNull(result.StandardOutput);
        Assert.NotNull(result.StandardError);
        Assert.True(result.ExitCode >= 0);
    }

    #endregion
}
