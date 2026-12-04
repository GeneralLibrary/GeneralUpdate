namespace GeneralUpdate.Drivelution.Core.Execution;

/// <summary>
/// Thrown when an external command exits with a non-zero exit code.
/// Marked retryable: command failures are usually transient (locks, races with other installers),
/// and the retry policy's default predicate consults this flag.
/// </summary>
public class CommandExecutionException : Exception
{
    /// <summary>
    /// The executable that failed.
    /// </summary>
    public string Command { get; }

    /// <summary>
    /// Process exit code.
    /// </summary>
    public int ExitCode { get; }

    /// <summary>
    /// Standard output captured before the failure.
    /// </summary>
    public string StandardOutput { get; }

    /// <summary>
    /// Standard error captured before the failure.
    /// </summary>
    public string StandardError { get; }

    /// <summary>
    /// Whether retrying the command may help (default true).
    /// </summary>
    public bool CanRetry { get; }

    public CommandExecutionException(
        string command,
        int exitCode,
        string standardOutput,
        string standardError,
        bool canRetry = true)
        : base($"Command '{command}' failed with exit code {exitCode}. Error: {standardError.Trim()}")
    {
        Command = command;
        ExitCode = exitCode;
        StandardOutput = standardOutput;
        StandardError = standardError;
        CanRetry = canRetry;
    }
}
