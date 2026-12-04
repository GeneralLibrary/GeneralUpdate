using GeneralUpdate.Extension.Common.Enums;
using System.Threading;
using System.Threading.Tasks;

namespace GeneralUpdate.Extension.Common.Models;

/// <summary>
/// Download task information
/// </summary>
public class DownloadTask
{
    /// <summary>
    /// Extension metadata
    /// </summary>
    public ExtensionMetadata Extension { get; set; } = null!;

    /// <summary>
    /// Save path for downloaded file
    /// </summary>
    public string SavePath { get; set; } = string.Empty;

    /// <summary>
    /// Current status
    /// </summary>
    public ExtensionUpdateStatus Status { get; set; }

    /// <summary>
    /// Progress percentage
    /// </summary>
    public int Progress { get; set; }

    /// <summary>
    /// Error message if failed
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Cancellation token source
    /// </summary>
    public CancellationTokenSource CancellationTokenSource { get; set; } = new();

    /// <summary>
    /// Completion signal: set to true when the download finished successfully, false when it
    /// failed or was cancelled. Callers can await this to wait for queue-processed downloads.
    /// </summary>
    public TaskCompletionSource<bool> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
