namespace GeneralUpdate.Drivelution.Core.Execution;

/// <summary>
/// Abstraction for safe, cross-platform command execution.
/// Passes arguments individually to avoid shell injection—no string concatenation into Arguments.
/// </summary>
public interface ICommandRunner
{
    /// <summary>
    /// Runs a command with the given arguments.
    /// </summary>
    /// <param name="command">Executable name or path.</param>
    /// <param name="arguments">Arguments passed individually (not shell-parsed).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="timeout">Optional per-command timeout. When it elapses the process tree is killed
    /// and a <see cref="TimeoutException"/> is thrown. The overall pipeline timeout still applies.</param>
    /// <returns>A <see cref="CommandResult"/> containing exit code, stdout, and stderr.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the process cannot be started.</exception>
    /// <exception cref="TimeoutException">Thrown when the per-command timeout elapses.</exception>
    Task<CommandResult> RunAsync(
        string command,
        string[] arguments,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null);

    /// <summary>
    /// Runs a command and throws a <see cref="CommandExecutionException"/> if the exit code is non-zero.
    /// </summary>
    /// <param name="command">Executable name or path.</param>
    /// <param name="arguments">Arguments passed individually.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="timeout">Optional per-command timeout.</param>
    /// <returns>A successful <see cref="CommandResult"/>.</returns>
    /// <exception cref="CommandExecutionException">Thrown when the process exits with a non-zero code.</exception>
    /// <exception cref="TimeoutException">Thrown when the per-command timeout elapses.</exception>
    Task<CommandResult> RunOrThrowAsync(
        string command,
        string[] arguments,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null);
}
