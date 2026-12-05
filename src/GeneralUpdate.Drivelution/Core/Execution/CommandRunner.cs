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
                // Which token fired decides between the exceptions (see ThrowIfPreempted).
                ThrowIfPreempted(cancellationToken, timeoutCts, command, timeout);
                throw;
            }
        }

        // How the wait ended says nothing about why: the kill callback above can make
        // WaitForExitAsync return normally for a process that was just killed, just as it can
        // make it throw OperationCanceledException. The token states are the reliable signal —
        // surface the preemption deterministically, caller cancellation first.
        ThrowIfPreempted(cancellationToken, timeoutCts, command, timeout);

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

    /// <summary>
    /// Throws for a wait that was preempted and returns otherwise: with
    /// <see cref="OperationCanceledException"/> when the caller cancelled, which takes precedence,
    /// and with <see cref="TimeoutException"/> when the per-command timeout elapsed (the process
    /// tree has been killed by then).
    /// </summary>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <param name="timeoutCts">The timeout's source; null when no timeout applies.</param>
    /// <param name="command">The command, for the message and the trace.</param>
    /// <param name="timeout">The per-command timeout, for the message.</param>
    internal static void ThrowIfPreempted(
        CancellationToken cancellationToken,
        CancellationTokenSource? timeoutCts,
        string command,
        TimeSpan? timeout)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (timeoutCts is { IsCancellationRequested: true })
        {
            var seconds = timeout?.TotalSeconds ?? 0;
            GeneralTracer.Warn($"CommandRunner: command '{command}' timed out after {seconds:F0}s (process tree killed).");
            throw new TimeoutException(
                $"Command '{command}' timed out after {seconds:F0} seconds.");
        }
    }
}
