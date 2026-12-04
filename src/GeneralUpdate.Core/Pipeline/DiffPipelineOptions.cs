using System;
using System.Threading;
using System.Threading.Tasks;

namespace GeneralUpdate.Core.Pipeline;

/// <summary>
/// Configures runtime options for <see cref="DiffPipeline"/>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="DiffPipelineOptions"/> defines the runtime behavior parameters of the differential pipeline.
/// These options can be configured via the fluent API of <see cref="DiffPipelineBuilder"/> or passed directly
/// to the <see cref="DiffPipeline"/> constructor.
/// </para>
/// <para>
/// Default values:
/// <list type="bullet">
///   <item><description><see cref="MaxDegreeOfParallelism"/> = 2 — Processes 2 files concurrently.</description></item>
///   <item><description><see cref="StopOnFirstError"/> = <c>false</c> — Continues processing other files on error.</description></item>
///   <item><description><see cref="MaxInputFileSize"/> = 0 — No limit (backward compatible).</description></item>
/// </list>
/// </para>
/// </remarks>
public sealed class DiffPipelineOptions
{
    /// <summary>
    /// Gets or sets the maximum number of files that can be processed concurrently.
    /// </summary>
    /// <value>
    /// The maximum number of files to process in parallel. The default value is 2.
    /// Set to 1 to force serial processing.
    /// </value>
    /// <remarks>
    /// <para>
    /// This property controls the initial count of the <see cref="System.Threading.SemaphoreSlim"/>
    /// used internally by <see cref="DiffPipeline"/> to limit the number of concurrent file processing tasks.
    /// </para>
    /// <para>
    /// Tuning recommendations:
    /// <list type="bullet">
    ///   <item><description>1: Fully serial execution, minimum memory usage, suitable for resource-constrained environments.</description></item>
    ///   <item><description>2 (default): Minimum parallelism, provides good performance gains in most environments.</description></item>
    ///   <item><description>4: Suitable for modern multi-core CPUs and SSD storage.</description></item>
    ///   <item><description>8+: Suitable for high-performance servers; be mindful of I/O saturation.</description></item>
    /// </list>
    /// </para>
    /// </remarks>
    public int MaxDegreeOfParallelism { get; set; } = 2;

    /// <summary>
    /// Gets or sets a value indicating whether the pipeline should stop immediately when a file processing error occurs.
    /// </summary>
    /// <value>
    /// If <c>true</c>, the first file error causes the pipeline to terminate immediately and throw an exception;
    /// if <c>false</c> (default), errors are logged and passed through progress reporting, and the pipeline
    /// continues processing remaining files.
    /// </value>
    /// <remarks>
    /// <para>
    /// When this property is <c>false</c>, a processing failure for an individual file does not affect other files.
    /// Failure information is passed to the progress reporter via the <see cref="DiffProgress.ErrorMessage"/> property.
    /// After processing completes, callers can inspect the results for each file.
    /// </para>
    /// <para>
    /// When this property is <c>true</c>, any file failure cancels all ongoing tasks and throws an exception
    /// to the caller. Suitable for update scenarios with high data consistency requirements.
    /// </para>
    /// </remarks>
    public bool StopOnFirstError { get; set; } = false;

    /// <summary>
    /// Gets or sets the maximum allowed file size (in bytes) for files processed by the binary differ.
    /// Files larger than this threshold cause an error rather than being loaded entirely into memory.
    /// </summary>
    /// <value>
    /// The maximum file size in bytes. The default value is 0, meaning no limit (backward compatible).
    /// Set to a positive value to reject oversized files before the differ allocates memory.
    /// Example: 512MB = 512 * 1024 * 1024.
    /// </value>
    /// <remarks>
    /// <para>
    /// The BSDIFF algorithm reads entire files into memory (old + new + up to 3x new file size in
    /// working buffers). For large files this can cause <see cref="OutOfMemoryException"/>.
    /// When <see cref="MaxInputFileSize"/> is set, the pipeline checks both old and new file sizes
    /// before invoking the differ and reports a clear error for oversized files.
    /// </para>
    /// <para>
    /// For incremental updates of very large files, consider splitting the file into smaller chunks
    /// or using an alternative differ with streaming support.
    /// </para>
    /// </remarks>
    public long MaxInputFileSize { get; set; } = 0;

    /// <summary>
    /// Gets or sets the callback used to recover from patch verification failures by downloading
    /// the full file.
    /// </summary>
    /// <value>
    /// A delegate receiving the target file path <em>relative to the application directory</em>
    /// and returning the local path of a freshly downloaded full copy of that file, or <c>null</c>
    /// (default) to disable fallback and let patch failures propagate to the caller.
    /// </value>
    /// <remarks>
    /// <para>
    /// When a patch fails any integrity check — the local base file does not match the hash the
    /// patch was generated against (<see cref="GeneralUpdate.Differential.PatchBaseMismatchException"/>),
    /// the produced file fails verification
    /// (<see cref="GeneralUpdate.Differential.PatchVerificationException"/>), or the patch itself is
    /// corrupt (<see cref="GeneralUpdate.Differential.PatchFormatException"/>) — applying it further
    /// would leave a corrupt file. With this delegate configured, the pipeline downloads the full
    /// file via the callback and completes the update from that copy instead.
    /// </para>
    /// <para>
    /// The callback owns the download (and may throw to abort the update); the pipeline never
    /// resolves URLs itself, keeping the pipeline independent of any download implementation.
    /// </para>
    /// </remarks>
    public Func<string, CancellationToken, Task<string>>? FullFileFallback { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="DiffPipeline.CleanAsync"/> packs the
    /// patch directory into a single GUBUNDLE1 container file
    /// (<c>generalupdate.gubundle</c>) instead of leaving loose per-file patches.
    /// </summary>
    /// <value>
    /// <c>true</c> to produce a single <c>generalupdate.gubundle</c> download;
    /// <c>false</c> (default) keeps the historical loose layout.
    /// </value>
    /// <remarks>
    /// <para>
    /// In bundle mode the whole patch directory — per-file patches, new/unknown files and the
    /// delete manifest — is packed into one container with per-entry and whole-package SHA256
    /// protection, so clients download exactly one file. On the client,
    /// <see cref="DiffPipeline.DirtyAsync"/> detects a bundle in the patch directory, verifies the
    /// package hash, materializes the original loose layout and proceeds with the standard flow
    /// (footer verification and full-file fallback included).
    /// </para>
    /// <para>
    /// Bundles require GeneralUpdate.Differential/Core 10.6.0+ on both the packing and the
    /// applying side; older clients cannot read the container.
    /// </para>
    /// </remarks>
    public bool ProduceBundle { get; set; }

    /// <summary>
    /// Gets or sets the minimum relative size savings a patch must offer before it is worth
    /// shipping. Expressed as a fraction of the original file size (0.05 = the patch must be
    /// smaller than 90% of the file); 0 disables the check (default).
    /// </summary>
    /// <remarks>
    /// When a generated patch is not small enough, it is discarded and the new-version file is
    /// shipped verbatim instead (the client receives it as an unknown/new file). This avoids
    /// patches whose download barely beats the full file.
    /// </remarks>
    public double MinSavingsRatio { get; set; }
}
