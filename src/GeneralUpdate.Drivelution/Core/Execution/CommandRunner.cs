using System.Diagnostics;
using System.Text;
using GeneralUpdate.Drivelution;

namespace GeneralUpdate.Drivelution.Core.Execution;

/// <summary>
/// Default implementation of <see cref="ICommandRunner"/>.
/// Uses <see cref="ProcessStartInfo.ArgumentList"/> for safe argument passing—no shell parsing,
/// no injection risk from paths with spaces or special characters.
/// </summary>
public class CommandRunner : ICommandRunner
{
    /// <inheritdoc/>
    public async Task<CommandResult> RunAsync(
        string command,
        string[] arguments,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = command,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Safe: each argument added individually, never parsed by a shell
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        GeneralTracer.Debug($"Running: {command} {string.Join(" ", arguments)}");

        using var process = new Process { StartInfo = psi };

        // stdout/stderr events arrive on separate thread-pool threads; guard all appends
        // (StringBuilder is not thread-safe).
        var outputLock = new object();
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (outputLock) stdout.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (outputLock) stderr.AppendLine(e.Data);
        };

        if (!process.Start())
            throw new InvalidOperationException($"Failed to start process: {command}");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = timeout is { TotalMilliseconds: > 0 }
            ? new CancellationTokenSource(timeout.Value)
            : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : null;
        var waitToken = linkedCts?.Token ?? cancellationToken;

        // Ensure the process is killed if the caller cancels the wait
        await using (waitToken.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
        }))
        {
            try
            {
                await process.WaitForExitAsync(waitToken);
            }
            catch (OperationCanceledException)
            {
                // Distinguish user cancellation from per-command timeout.
                if (timeoutCts is not null && timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    var seconds = timeout?.TotalSeconds ?? 0;
                    GeneralTracer.Warn($"CommandRunner: command '{command}' timed out after {seconds:F0}s (process tree killed).");
                    throw new TimeoutException(
                        $"Command '{command}' timed out after {seconds:F0} seconds.");
                }

                throw;
            }
        }

        // The kill-vs-exit observation is racy: WaitForExitAsync can return normally
        // for a process that was just killed by cancellation. A cancelled wait always
        // means "preempted" — surface it as OperationCanceledException deterministically.
        cancellationToken.ThrowIfCancellationRequested();

        string outText, errText;
        lock (outputLock)
        {
            outText = stdout.ToString();
            errText = stderr.ToString();
        }

        return new CommandResult
        {
            ExitCode = process.ExitCode,
            StandardOutput = outText,
            StandardError = errText
        };
    }

    /// <inheritdoc/>
    public async Task<CommandResult> RunOrThrowAsync(
        string command,
        string[] arguments,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        var result = await RunAsync(command, arguments, cancellationToken, timeout);

        if (!result.Success)
        {
            throw new CommandExecutionException(
                command,
                result.ExitCode,
                result.StandardOutput,
                result.StandardError);
        }

        return result;
    }
}
