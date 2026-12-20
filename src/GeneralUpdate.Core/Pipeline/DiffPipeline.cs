using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Core.Differential;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.HashAlgorithms;
using GeneralUpdate.Core.JsonContext;
using GeneralUpdate.Core.Models;
using GeneralUpdate.Differential;
using GeneralUpdate.Differential.Abstractions;
using GeneralUpdate.Differential.Differ;

namespace GeneralUpdate.Core.Pipeline;

/// <summary>
/// Parallel differential pipeline supporting configurable parallelism, progress reporting, pluggable matchers,
/// and cancellation tokens. Provides "Clean" (generate patches) and "Dirty" (apply patches) operation modes.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="DiffPipeline"/> is the core execution engine of the GeneralUpdate differential update mechanism.
/// It uses binary differ algorithms (such as HDiffPatch) to generate and apply binary differential patches
/// between application files, significantly reducing the size of update packages.
/// </para>
/// <para>
/// Two primary operation modes:
/// <list type="table">
///   <listheader>
///     <term>Mode</term>
///     <description>Method</description>
///     <description>Description</description>
///   </listheader>
///   <item>
///     <term>Clean Mode</term>
///     <description><see cref="CleanAsync"/></description>
///     <description>
///       Compares the old version (source) and new version (target) directories, generating .patch files for
///       files that have changed. New files are copied directly, and deleted files are recorded in a deletion
///       manifest. This mode is used on the server/publishing side.
///     </description>
///   </item>
///   <item>
///     <term>Dirty Mode</term>
///     <description><see cref="DirtyAsync"/></description>
///     <description>
///       Applies patch files to the client's old version files in parallel, producing updated files.
///       This mode is used during client-side updates.
///     </description>
///   </item>
/// </list>
/// </para>
/// <para>
/// Use <see cref="DiffPipelineBuilder"/> for fluent configuration, or instantiate directly via constructors.
/// Both operations support concurrency control via <see cref="SemaphoreSlim"/> (configured through
/// <see cref="DiffPipelineOptions.MaxDegreeOfParallelism"/>), file-level progress reporting via
/// <see cref="IProgress{DiffProgress}"/>, and cancellation via <see cref="CancellationToken"/>.
/// </para>
/// <para>
/// File processing strategy:
/// <list type="bullet">
///   <item><description>Changed files: Generate/apply binary patches.</description></item>
///   <item><description>New files: Copy directly.</description></item>
///   <item><description>Deleted files: Recorded in <c>generalupdate.delete.json</c>; removed during dirty mode execution.</description></item>
///   <item><description>Unchanged files: Skipped.</description></item>
/// </list>
/// </para>
/// </remarks>
public class DiffPipeline
{
    private readonly DiffPipelineOptions _options;
    private readonly IBinaryDiffer _binaryDiffer;
    private readonly ICleanMatcher _cleanMatcher;
    private readonly IDirtyMatcher _dirtyMatcher;
    private readonly IProgress<DiffProgress>? _progress;

    private const string PatchExtension = ".patch";
    private const string DeleteListFileName = "generalupdate.delete.json";
    private const string BundleFileName = "generalupdate.gubundle";

    /// <summary>
    /// Initializes a new pipeline instance with default options, default binary differ
    /// (<see cref="BlockHashDiffer"/>), and default matchers.
    /// </summary>
    /// <remarks>
    /// This constructor is suitable for most scenarios and requires no additional configuration.
    /// The default parallelism is 2 (via <see cref="DiffPipelineOptions"/> defaults),
    /// and the default binary differ is <see cref="BlockHashDiffer"/>.
    /// </remarks>
    public DiffPipeline()
        : this(new DiffPipelineOptions(), GeneralDifferential.Create(DifferentialAlgorithm.BlockHash), null, null, null)
    {
    }

    /// <summary>
    /// Initializes a new pipeline instance with the specified options and the default binary differ.
    /// </summary>
    /// <param name="options">The pipeline options for configuring parameters such as parallelism. Must not be <c>null</c>.</param>
    /// <remarks>
    /// Suitable for scenarios that require custom parallelism or error handling strategies while using
    /// the default binary differ algorithm.
    /// </remarks>
    public DiffPipeline(DiffPipelineOptions options)
        : this(options, GeneralDifferential.Create(DifferentialAlgorithm.BlockHash), null, null, null)
    {
    }

    /// <summary>
    /// Initializes a new pipeline instance with full configuration.
    /// </summary>
    /// <param name="options">The pipeline options containing parallelism, error handling, and other settings. Must not be <c>null</c>.</param>
    /// <param name="binaryDiffer">The binary differ responsible for generating and applying binary patches. Must not be <c>null</c>.</param>
    /// <param name="cleanMatcher">
    /// The file matcher used during the Clean phase (<see cref="CleanAsync"/>). Compares file nodes between
    /// the old and new directories. If <c>null</c>, <see cref="DefaultCleanMatcher"/> is used.
    /// </param>
    /// <param name="dirtyMatcher">
    /// The file matcher used during the Dirty phase (<see cref="DirtyAsync"/>). Matches patch files to their
    /// corresponding old version files. If <c>null</c>, <see cref="DefaultDirtyMatcher"/> is used.
    /// </param>
    /// <param name="progress">
    /// An optional progress reporter for receiving file-level processing progress updates.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="options"/> or <paramref name="binaryDiffer"/> is <c>null</c>.
    /// </exception>
    /// <remarks>
    /// This constructor is suitable for advanced scenarios requiring full control over the binary differ,
    /// matchers, and progress reporting. The fluent API provided by <see cref="DiffPipelineBuilder"/>
    /// is recommended for configuration.
    /// </remarks>
    public DiffPipeline(
        DiffPipelineOptions options,
        IBinaryDiffer binaryDiffer,
        ICleanMatcher? cleanMatcher = null,
        IDirtyMatcher? dirtyMatcher = null,
        IProgress<DiffProgress>? progress = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _binaryDiffer = binaryDiffer ?? throw new ArgumentNullException(nameof(binaryDiffer));
        _cleanMatcher = cleanMatcher ?? new DefaultCleanMatcher();
        _dirtyMatcher = dirtyMatcher ?? new DefaultDirtyMatcher();
        _progress = progress;
    }

    /// <summary>
    /// Initializes a new pipeline instance with the specified options, binary differ, and progress reporter
    /// (backward-compatible constructor).
    /// </summary>
    /// <param name="options">The pipeline options. Must not be <c>null</c>.</param>
    /// <param name="binaryDiffer">The binary differ. Must not be <c>null</c>.</param>
    /// <param name="progress">An optional progress reporter.</param>
    /// <remarks>
    /// This constructor is provided only for binary compatibility. New code should use the overload that
    /// accepts <c>ICleanMatcher</c> and <c>IDirtyMatcher</c> parameters.
    /// </remarks>
    public DiffPipeline(DiffPipelineOptions options, IBinaryDiffer binaryDiffer, IProgress<DiffProgress>? progress = null)
        : this(options, binaryDiffer, null, null, progress)
    {
    }

    /// <summary>
    /// Compares the source directory (old version) and target directory (new version), generating differential
    /// patches in parallel for files that have changed.
    /// </summary>
    /// <param name="sourcePath">The old version application directory path. This directory must exist.</param>
    /// <param name="targetPath">The new version application directory path. This directory must exist.</param>
    /// <param name="patchPath">The patch file output directory path. Created automatically if it does not exist.</param>
    /// <param name="progress">An optional progress reporter that overrides the one set in the constructor. Receives file-level processing progress updates.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the ongoing patch generation operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="sourcePath"/>, <paramref name="targetPath"/>, or <paramref name="patchPath"/> is <c>null</c> or whitespace.
    /// </exception>
    /// <exception cref="DirectoryNotFoundException">
    /// Thrown when the directory specified by <paramref name="sourcePath"/> or <paramref name="targetPath"/> does not exist.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when the operation is canceled via <paramref name="cancellationToken"/>.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Detailed workflow:
    /// <list type="number">
    ///   <item><description>Validates that the input directories exist.</description></item>
    ///   <item><description>Uses <see cref="ICleanMatcher.Compare"/> to compare the old and new directories,
    ///         identifying changed files (DifferentNodes) and new files (LeftNodes).</description></item>
    ///   <item><description>For each changed file: computes the relative path, creates a temporary directory,
    ///         and uses <see cref="IBinaryDiffer.CleanAsync"/> to generate a .patch file.</description></item>
    ///   <item><description>For each new file: copies it directly to the corresponding location in the patch output directory.</description></item>
    ///   <item><description>Generates a <c>generalupdate.delete.json</c> manifest recording files that have been
    ///         deleted from the new version (no longer present in the old version).</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// File processing is controlled by a <see cref="SemaphoreSlim"/> with the maximum concurrency determined
    /// by <see cref="DiffPipelineOptions.MaxDegreeOfParallelism"/>. If <see cref="DiffPipelineOptions.StopOnFirstError"/>
    /// is <c>false</c> (default), failure of an individual file does not affect processing of other files,
    /// and error details are passed through the progress reporting mechanism. If <c>true</c>, any file failure
    /// immediately terminates all processing.
    /// </para>
    /// </remarks>
    public async Task CleanAsync(
        string sourcePath,
        string targetPath,
        string patchPath,
        IProgress<DiffProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var reporter = progress ?? _progress;
        ValidateDirectories(sourcePath, targetPath, patchPath);

        // Relative directories are accepted, but everything downstream (the directory comparison in
        // the storage layer, the relative path handed to the fallback, bundle packing) needs
        // canonical paths: the storage layer resolves paths through URIs, which reject relative roots.
        sourcePath = Path.GetFullPath(sourcePath);
        targetPath = Path.GetFullPath(targetPath);
        patchPath = Path.GetFullPath(patchPath);

        var comparisonResult = _cleanMatcher.Compare(sourcePath, targetPath);
        var differentFiles = comparisonResult.DifferentNodes.ToList();
        var leftNodes = comparisonResult.LeftNodes.ToList();

        int total = differentFiles.Count;
        if (total == 0)
        {
            // No content changes, but the new version may still have removed files —
            // the delete manifest must be written in that "deletions-only" case too.
            WriteDeleteManifest(sourcePath, targetPath, patchPath);
            reporter?.Report(DiffProgress.Complete(0));
            if (_options.ProduceBundle)
                await WrapIntoBundle(patchPath, targetPath, cancellationToken);
            return;
        }

        int completed = 0;
        var cleanFailures = new List<Exception>();
        using var semaphore = new SemaphoreSlim(_options.MaxDegreeOfParallelism);

        // Index previous-version nodes by relative path: Match filters candidates by
        // path+name, so handing it the (usually single) bucket avoids rescanning the
        // whole node list for every changed file (O(n^2) on large update sets).
        var leftNodesByPath = new Dictionary<string, List<FileNode>>(StringComparer.OrdinalIgnoreCase);
        foreach (var leftNode in leftNodes)
        {
            if (!leftNodesByPath.TryGetValue(leftNode.RelativePath, out var bucket))
                leftNodesByPath[leftNode.RelativePath] = bucket = new List<FileNode>(1);
            bucket.Add(leftNode);
        }

        var tasks = differentFiles.Select(file => Task.Run(async () =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var tempDir = GetTempDirectory(file, targetPath, patchPath);
                var oldFile = _cleanMatcher.Match(file,
                    leftNodesByPath.TryGetValue(file.RelativePath, out var candidates)
                        ? candidates
                        : (IEnumerable<FileNode>)Array.Empty<FileNode>());

                if (oldFile != null)
                {
                    if (!StorageManager.HashEquals(oldFile.FullName, file.FullName))
                    {
                        ValidateFileSize(oldFile.FullName, file.FullName);
                        var tempPatchPath = Path.Combine(tempDir, $"{file.Name}{PatchExtension}");
                        await _binaryDiffer.CleanAsync(oldFile.FullName, file.FullName, tempPatchPath, cancellationToken);

                        // Ship the new-version file verbatim when the patch barely saves anything.
                        var ratio = _options.MinSavingsRatio;
                        var extension = Path.GetExtension(file.FullName);
                        if (ratio > 0 && !System.Linq.Enumerable.Contains(BlackDefaults.DefaultFormats, extension, System.StringComparer.OrdinalIgnoreCase))
                        {
                            var patchLength = new FileInfo(tempPatchPath).Length;
                            var originalLength = new FileInfo(file.FullName).Length;
                            if (patchLength >= originalLength * (1 - ratio))
                            {
                                File.Delete(tempPatchPath);
                                File.Copy(file.FullName, Path.Combine(tempDir, file.Name), overwrite: true);
                                GeneralTracer.Warn(
                                    $"DiffPipeline: patch for '{file.Name}' saves less than {ratio:P0}; shipping the full file instead.");
                            }
                        }
                    }
                }
                else
                {
                    File.Copy(file.FullName, Path.Combine(tempDir, Path.GetFileName(file.FullName)), true);
                }

                int done = Interlocked.Increment(ref completed);
                reporter?.Report(new DiffProgress(done, total, file.Name));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!_options.StopOnFirstError)
            {
                // Record instead of silently swallowing: a package missing a patch for one
                // file must fail production, otherwise clients install a partial update.
                GeneralTracer.Error($"DiffPipeline: failed to generate clean diff for '{file.FullName}'. {ex.Message}", ex);
                lock (cleanFailures)
                {
                    cleanFailures.Add(new InvalidOperationException($"Failed to generate patch for '{file.FullName}': {ex.Message}", ex));
                }
                int done = Interlocked.Increment(ref completed);
                reporter?.Report(new DiffProgress(done, total, file.Name, ex.Message));
            }
            finally
            {
                semaphore.Release();
            }
        }, cancellationToken));

        await Task.WhenAll(tasks);

        // A package produced despite per-file generation failures is incomplete by definition —
        // fail rather than bundling it.
        if (cleanFailures.Count > 0)
            throw new AggregateException($"{cleanFailures.Count} file(s) failed during differential patch generation.", cleanFailures);

        WriteDeleteManifest(sourcePath, targetPath, patchPath);

        reporter?.Report(DiffProgress.Complete(total));

        if (_options.ProduceBundle)
            await WrapIntoBundle(patchPath, targetPath, cancellationToken);
    }

    /// <summary>
    /// Writes <see cref="DeleteListFileName"/> listing files present in <paramref name="sourcePath"/>
    /// but absent from <paramref name="targetPath"/>. A no-op when there are no deletions.
    /// </summary>
    private void WriteDeleteManifest(string sourcePath, string targetPath, string patchPath)
    {
        var exceptFiles = _cleanMatcher.Except(sourcePath, targetPath)?.ToList();
        if (exceptFiles is { Count: > 0 })
        {
            var deletePath = Path.Combine(patchPath, DeleteListFileName);
            StorageManager.CreateJson(deletePath, exceptFiles, FileNodesJsonContext.Default.ListFileNode);
        }
    }

    /// <summary>
    /// Applies patch files from <paramref name="patchPath"/> to the old version files in <paramref name="appPath"/> in parallel.
    /// </summary>
    /// <param name="appPath">The application installation directory (containing old version files).</param>
    /// <param name="patchPath">The directory containing patch files.</param>
    /// <param name="progress">An optional progress reporter that overrides the one set in the constructor.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the ongoing patch application operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <remarks>
    /// <para>
    /// Detailed workflow:
    /// <list type="number">
    ///   <item><description>If <paramref name="appPath"/> or <paramref name="patchPath"/> does not exist, returns immediately.</description></item>
    ///   <item><description>Scans all files in the patch directory (skipping blacklisted directories), finds the
    ///         <c>generalupdate.delete.json</c> file, and performs file deletion.</description></item>
    ///   <item><description>Uses <see cref="IDirtyMatcher.Match"/> to pair patch files with their corresponding old version files.</description></item>
    ///   <item><description>For each matched file pair, safely applies the patch using a temporary file strategy:
    ///         first writes the patch result to a temporary file, then on success deletes the original file and
    ///         moves the temporary file to the original location, ensuring failures during application do not
    ///         corrupt the original file.</description></item>
    ///   <item><description>Copies all unknown/new files not present in the patch manifest to the application directory.</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// Deletion manifest handling details:
    /// If the patch directory contains a <c>generalupdate.delete.json</c> file, this file records the
    /// SHA256 hash values of files that have been deleted in the new version. The system identifies and removes
    /// these files by comparing the recorded hash values with the SHA256 hash of each current file.
    /// </para>
    /// <para>
    /// Temporary file strategy:
    /// The <see cref="ApplyPatch"/> method uses a temporary file name of the format <c>{randomFileName}_{originalFileName}</c>.
    /// The original file is only replaced after the patch has been successfully applied. This strategy minimizes
    /// the risk of data loss in the event of an application failure.
    /// </para>
    /// <para>
    /// Finally, <see cref="CopyUnknownFiles"/> cleans up the patch directory and copies all new files to the
    /// application directory.
    /// </para>
    /// </remarks>
    public async Task DirtyAsync(
        string appPath,
        string patchPath,
        IProgress<DiffProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var reporter = progress ?? _progress;
        if (!Directory.Exists(appPath) || !Directory.Exists(patchPath)) return;

        // Canonical paths, see CleanAsync: the storage layer cannot deal with relative roots.
        appPath = Path.GetFullPath(appPath);
        patchPath = Path.GetFullPath(patchPath);

        await MaterializeBundleIfNeeded(patchPath, cancellationToken);

        var skipDirectory = BlackDefaults.DefaultDirectories;
        var patchFiles = StorageManager.GetAllFiles(patchPath, skipDirectory).ToList();
        var oldFiles = StorageManager.GetAllFiles(appPath, skipDirectory).ToList();

        HandleDeleteList(appPath, patchFiles, oldFiles);
        oldFiles = StorageManager.GetAllFiles(appPath, skipDirectory).ToList();

        int total = oldFiles.Count;
        if (total == 0)
        {
            reporter?.Report(DiffProgress.Complete(0));
            await CopyUnknownFiles(appPath, patchPath);
            return;
        }

        int completed = 0;
        var applyFailures = new List<Exception>();
        using var semaphore = new SemaphoreSlim(_options.MaxDegreeOfParallelism);

        // Pre-group patch files by mirror-relative directory: the per-file candidate
        // lookup below must not rescan the whole patch list (O(n*m) on large sets).
        var patchesByDirectory = new Dictionary<string, List<FileInfo>>(PathKeyComparer);
        foreach (var patchFile in patchFiles)
        {
            var patchDirectory = GetRelativeDirectory(patchPath, patchFile.FullName);
            if (!patchesByDirectory.TryGetValue(patchDirectory, out var patchBucket))
                patchesByDirectory[patchDirectory] = patchBucket = new List<FileInfo>();
            patchBucket.Add(patchFile);
        }

        var matchedPairs = new List<(FileInfo OldFile, FileInfo PatchFile)>();
        foreach (var oldFile in oldFiles)
        {
            // Restrict candidates to the mirror subdirectory first. Matching by file name
            // alone across a flat list pairs e.g. plugins/a/x.dll with plugins/b/x.dll.patch
            // whenever two updated files share a name.
            var relativeDir = GetRelativeDirectory(appPath, oldFile.FullName);
            var candidates = patchesByDirectory.TryGetValue(relativeDir, out var bucket)
                ? bucket
                : (IEnumerable<FileInfo>)Array.Empty<FileInfo>();
            var patchFile = _dirtyMatcher.Match(oldFile, candidates);
            if (patchFile != null)
                matchedPairs.Add((oldFile, patchFile));
        }

        var tasks = matchedPairs.Select(pair => Task.Run(async () =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ApplyPatch(appPath, pair.OldFile.FullName, pair.PatchFile.FullName, cancellationToken);

                int done = Interlocked.Increment(ref completed);
                reporter?.Report(new DiffProgress(done, total, pair.OldFile.Name));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!_options.StopOnFirstError)
            {
                // Dirty-side failures leave user files at the old version. Record every one
                // and fail the whole apply after the batch — reporting "success" here would
                // start a half-new/half-old application.
                GeneralTracer.Error($"DiffPipeline: failed to apply patch '{pair.PatchFile.FullName}' to '{pair.OldFile.FullName}', the file keeps its old version. {ex.Message}", ex);
                lock (applyFailures)
                {
                    applyFailures.Add(new InvalidOperationException(
                        $"Failed to apply patch '{pair.PatchFile.Name}' to '{pair.OldFile.Name}': {ex.Message}", ex));
                }
                int done = Interlocked.Increment(ref completed);
                reporter?.Report(new DiffProgress(done, total, pair.OldFile.Name, ex.Message));
            }
            finally
            {
                semaphore.Release();
            }
        }, cancellationToken));

        await Task.WhenAll(tasks);

        if (applyFailures.Count > 0)
        {
            reporter?.Report(DiffProgress.Complete(total));
            throw new AggregateException(
                $"{applyFailures.Count} file(s) failed while applying the differential update.", applyFailures);
        }

        reporter?.Report(DiffProgress.Complete(total));
        await CopyUnknownFiles(appPath, patchPath);
    }

    /// <summary>Path comparison used for mirror-directory matching (Windows is case-insensitive).</summary>
    private static readonly StringComparison PathComparison =
        Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly System.Collections.Generic.IEqualityComparer<string> PathKeyComparer =
        Path.DirectorySeparatorChar == '\\' ? System.StringComparer.OrdinalIgnoreCase : System.StringComparer.Ordinal;

    /// <summary>
    /// Returns the directory of <paramref name="fullPath"/> relative to <paramref name="root"/>
    /// using forward slashes, or an empty string for a file directly in the root.
    /// </summary>
    private static string GetRelativeDirectory(string root, string fullPath)
    {
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, PathComparison)) return string.Empty;
        var relative = fullPath.Substring(prefix.Length);
        var dir = Path.GetDirectoryName(relative);
        return string.IsNullOrEmpty(dir) ? string.Empty : dir.Replace('\\', '/');
    }

    /// <summary>
    /// Safely applies a single patch file to the corresponding application file using a temporary file strategy.
    /// </summary>
    /// <param name="appPath">The application installation directory containing <paramref name="appFilePath"/> (used to compute the relative path passed to the fallback callback).</param>
    /// <param name="appFilePath">The full path to the application file to update.</param>
    /// <param name="patchFilePath">The full path to the patch file.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <remarks>
    /// <para>
    /// This method executes the following steps:
    /// <list type="number">
    ///   <item><description>Checks whether the application file and patch file both exist; skips if either does not exist.</description></item>
    ///   <item><description>Creates a temporary file in the same directory as the application file
    ///         (file name format: <c>{randomFileName}_{originalFileName}</c>).</description></item>
    ///   <item><description>Calls <see cref="IBinaryDiffer.DirtyAsync"/> to apply the patch to the original file,
    ///         writing output to the temporary file.</description></item>
    ///   <item><description>If the patch fails an integrity check (see <see cref="PatchException"/>) and
    ///         <see cref="DiffPipelineOptions.FullFileFallback"/> is configured, the full file is obtained via
    ///         the callback and written to the temporary file instead; otherwise the exception propagates.</description></item>
    ///   <item><description>If the temporary file exists, atomically replaces the original file with it.</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// This "write to temp file then replace original" strategy ensures that if a failure occurs during
    /// patch application, the original file is not corrupted or lost.
    /// </para>
    /// </remarks>
    private async Task ApplyPatch(string appPath, string appFilePath, string patchFilePath, CancellationToken ct)
    {
        if (!File.Exists(appFilePath) || !File.Exists(patchFilePath)) return;

        var tempPath = Path.Combine(
            Path.GetDirectoryName(appFilePath)!,
            $"{Path.GetRandomFileName()}_{Path.GetFileName(appFilePath)}");

        try
        {
            try
            {
                await _binaryDiffer.DirtyAsync(appFilePath, tempPath, patchFilePath, ct);
            }
            catch (PatchException ex) when (_options.FullFileFallback != null)
            {
                // The patch (or the local base file) failed an integrity check — applying it any
                // further would leave a corrupt file. Degrade to the full file supplied by the
                // caller; the original file is still untouched at this point.
                var relativePath = GetAppRelativePath(appPath, appFilePath);
                GeneralTracer.Warn(
                    $"DiffPipeline: patch for '{relativePath}' failed integrity verification ({ex.GetType().Name}); " +
                    "falling back to the full file.");
                var fullFilePath = await _options.FullFileFallback(relativePath, ct);
                if (string.IsNullOrWhiteSpace(fullFilePath) || !File.Exists(fullFilePath))
                    throw new InvalidOperationException(
                        $"Full-file fallback returned no usable file for '{relativePath}'.", ex);
                File.Copy(fullFilePath, tempPath, overwrite: true);
            }

            if (File.Exists(tempPath))
            {
                if (File.Exists(appFilePath))
                {
                    File.SetAttributes(appFilePath, FileAttributes.Normal);
                    try
                    {
                        // File.Replace swaps temp and original atomically — unlike
                        // delete-then-move, a failure here can never leave the original lost.
                        File.Replace(tempPath, appFilePath, null);
                        return;
                    }
                    catch (PlatformNotSupportedException)
                    {
                        // FAT32/exFAT and similar — fall through to an overwriting copy.
                    }
                }
                else
                {
                    File.Move(tempPath, appFilePath);
                    return;
                }

                // Overwriting copy never deletes the original first, so a mid-copy
                // failure cannot lose the file (the temp file is cleaned up by the caller).
                File.Copy(tempPath, appFilePath, overwrite: true);
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Clean up the half-written temp file; the original stays intact
            // (File.Replace is atomic, and failures before it never touch the original).
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (Exception cleanupEx)
            {
                GeneralTracer.Warn($"DiffPipeline: failed to clean up the temp file '{tempPath}': {cleanupEx.Message}");
            }
            throw;
        }
    }

    /// <summary>
    /// Packs the patch directory into a single <see cref="BundleFileName"/> container
    /// (<c>*.patch</c> files become patch entries; the delete manifest and new/unknown files
    /// become raw entries). The container carries per-entry and whole-package SHA256 protection.
    /// On success the loose files are removed so clients download exactly one file.
    /// </summary>
    private async Task WrapIntoBundle(string patchPath, string targetPath, CancellationToken cancellationToken)
    {
        var bundlePath = Path.Combine(patchPath, BundleFileName);
        var files = StorageManager.GetAllFiles(patchPath, BlackDefaults.DefaultDirectories)
            .Where(f => !f.Name.Equals(BundleFileName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (files.Count == 0)
            return;

            var hashAlgorithm = new Sha256HashAlgorithm();
            using var writer = new BundleWriter();
            var packed = new List<string>();
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = GetAppRelativePath(patchPath, file.FullName);
                // AddAsync consumes and disposes the payload; the using covers the argument
                // validation that runs before it takes ownership.
                using var payload = file.OpenRead();
                if (file.Extension.Equals(PatchExtension, StringComparison.OrdinalIgnoreCase))
            {
                // Patch entry: the expected target SHA comes from the corresponding new-version file.
                var targetFile = Path.Combine(targetPath,
                    relativePath.Substring(0, relativePath.Length - PatchExtension.Length)
                        .Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(targetFile))
                    throw new FileNotFoundException(
                        $"Bundle packing: no new-version file corresponds to patch '{relativePath}'.", targetFile);

                await writer.AddAsync(relativePath, payload, hashAlgorithm.ComputeHash(targetFile),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await writer.AddAsync(relativePath, payload, isRaw: true, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }

            packed.Add(file.FullName);
        }

        using (var output = File.Create(bundlePath))
            writer.WriteTo(output);

        // Only the container remains so clients download exactly one file. Removal is best-effort:
        // a locked leftover does not invalidate the bundle (Dirty overwrites loose copies anyway).
        foreach (var path in packed)
        {
            try { File.Delete(path); }
            catch (Exception ex)
            {
                GeneralTracer.Warn($"DiffPipeline: could not remove loose file '{path}' after bundling. {ex.Message}");
            }
        }
    }

        /// <summary>
        /// When the patch directory contains a <see cref="BundleFileName"/> container, verifies its
        /// package hash and materializes the original loose layout (patches, new files, delete
        /// manifest) so the rest of the dirty flow runs unchanged. Materialization is confined to
        /// <paramref name="patchPath"/> and verifies every entry's SHA256; it overwrites existing
        /// loose copies — the bundle is the source of truth in bundle mode.
        /// </summary>
        private static async Task MaterializeBundleIfNeeded(string patchPath, CancellationToken cancellationToken)
        {
            var bundlePath = Path.Combine(patchPath, BundleFileName);
            if (!File.Exists(bundlePath))
                return;

            try
            {
                using var reader = BundleReader.OpenFile(bundlePath);
                await reader.ExtractToDirectoryAsync(patchPath, cancellationToken).ConfigureAwait(false);
            }
            catch (PatchException ex)
            {
                // The bundle is the whole download and it is unusable. Log before rethrowing: at
                // this point not a single application file has been touched.
                GeneralTracer.Error(
                    $"DiffPipeline: bundle '{bundlePath}' is unusable, no application file has been modified. {ex.Message}", ex);
                throw;
            }
        }

        /// <summary>
        /// Computes the application-relative path for a file, with forward-slash separators and no URL
        /// escaping on every target framework — the stable contract passed to
        /// <see cref="DiffPipelineOptions.FullFileFallback"/> (directly usable as a URL fragment).
        /// </summary>
        /// <exception cref="ArgumentException">Thrown (netstandard2.0 builds) when the file is not located under the root.</exception>
        private static string GetAppRelativePath(string appPath, string appFilePath)
        {
#if NET6_0_OR_GREATER
            var relative = Path.GetRelativePath(appPath, appFilePath);
#else
            // netstandard2.0 has no Path.GetRelativePath, and URI arithmetic is not a substitute:
            // it rejects relative roots (".\app") and unescaped Unix roots, and rewrites paths that
            // contain '#', '%' or '?'. Derive the path textually from canonicalised paths instead.
            var root = Path.GetFullPath(appPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(appFilePath);
            var comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            bool isUnderRoot = full.StartsWith(root, comparison)
                               && full.Length > root.Length
                               && (full[root.Length] == Path.DirectorySeparatorChar
                                   || full[root.Length] == Path.AltDirectorySeparatorChar);
            if (!isUnderRoot)
            {
                throw new ArgumentException(
                    $"'{appFilePath}' is not located under '{appPath}'.", nameof(appFilePath));
            }

            var relative = full.Substring(root.Length + 1);
#endif
            return relative.Replace('\\', '/');
        }

    /// <summary>
    /// Processes the deletion manifest (generalupdate.delete.json) and removes obsolete files from the application directory.
    /// </summary>
    /// <param name="appPath">The application installation directory.</param>
    /// <param name="patchFiles">The list of files in the patch directory.</param>
    /// <param name="oldFiles">The list of files in the application directory.</param>
    /// <remarks>
    /// <para>
    /// A file is deleted only when BOTH its content hash AND its application-relative path
    /// match a manifest entry. Matching on hash alone used to delete unrelated copies of the
    /// same content living in other subdirectories (the same dll shipped under several plugin
    /// folders, or a file that merely moved directories).
    /// </para>
    /// <para>
    /// Per-file deletion errors (e.g. a locked file) are collected and surfaced together
    /// instead of aborting the whole apply before any patch runs.
    /// </para>
    /// </remarks>
    private static void HandleDeleteList(string appPath, IEnumerable<FileInfo> patchFiles, List<FileInfo> oldFiles)
    {
        var json = patchFiles.FirstOrDefault(i => i.Name.Equals(DeleteListFileName, StringComparison.OrdinalIgnoreCase));
        if (json == null) return;

        var deleteFiles = StorageManager.GetJson<List<FileNode>>(json.FullName, FileNodesJsonContext.Default.ListFileNode);
        if (deleteFiles == null) return;

        // Key entries by forward-slash relative path; hash is checked in addition.
        var deleteByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var del in deleteFiles)
        {
            if (string.IsNullOrEmpty(del.RelativePath) || string.IsNullOrEmpty(del.Hash)) continue;
            // RelativePath is produced from Uri.MakeRelativeUri on the clean side and is
            // therefore percent-encoded; normalize it back to a plain file system path.
            var relative = Uri.UnescapeDataString(del.RelativePath).Replace('\\', '/');
            deleteByPath[relative] = del.Hash;
        }
        if (deleteByPath.Count == 0) return;

        // Exclude .patch files from oldFiles — they are patch input, not app files.
        var appFiles = oldFiles
            .Where(f => !Path.GetExtension(f.FullName)
                .Equals(PatchExtension, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (appFiles.Count == 0) return;

        var hashAlgorithm = new Sha256HashAlgorithm();
        var failures = new List<Exception>();
        foreach (var file in appFiles)
        {
            if (!File.Exists(file.FullName)) continue;

            var relativePath = GetRelativeDirectory(appPath, file.FullName);
            var fileName = file.Name.Replace('\\', '/');
            var relative = string.IsNullOrEmpty(relativePath) ? fileName : relativePath + "/" + fileName;
            if (!deleteByPath.TryGetValue(relative, out var expectedHash)) continue;

            var fileHash = hashAlgorithm.ComputeHash(file.FullName);
            if (!string.Equals(fileHash, expectedHash, StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                File.SetAttributes(file.FullName, FileAttributes.Normal);
                File.Delete(file.FullName);
            }
            catch (Exception ex)
            {
                GeneralTracer.Warn($"DiffPipeline: failed to delete obsolete file '{file.FullName}': {ex.Message}");
                failures.Add(new IOException($"Failed to delete obsolete file '{relative}': {ex.Message}", ex));
            }
        }

        if (failures.Count > 0)
            throw new AggregateException("Some obsolete files could not be removed.", failures);
    }

    /// <summary>
    /// Copies new files from the patch directory (files not present in the old version) to the application
    /// directory, then cleans up the patch directory.
    /// </summary>
    /// <param name="appPath">The application directory path.</param>
    /// <param name="patchPath">The patch directory path.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <remarks>
    /// <para>
    /// This method performs the following operations:
    /// <list type="number">
    ///   <item><description>Compares the application directory and patch directory to identify files that are new
    ///         in the patch directory.</description></item>
    ///   <item><description>Filters out files with blacklisted formats (e.g., executable file extensions).</description></item>
    ///   <item><description>Copies the new files to the corresponding locations in the application directory,
    ///         automatically creating any missing subdirectories.</description></item>
    ///   <item><description>Finally, deletes the entire patch directory to complete cleanup.</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// This step is executed in the final phase of the dirty mode to ensure all new files are correctly
    /// merged into the application directory.
    /// </para>
    /// </remarks>
    private static Task CopyUnknownFiles(string appPath, string patchPath)
    {
        return Task.Run(() =>
        {
            // Enumerate the patch tree directly and mirror it by relative path instead of
            // relying on the storage-layer tree comparison, which pairs files by enumeration
            // position and can miss new files that share names across subdirectories.
            var skipDirectory = BlackDefaults.DefaultDirectories;
            var patchFiles = StorageManager.GetAllFiles(patchPath, skipDirectory);
            var patchPrefix = patchPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var hashAlgorithm = new Sha256HashAlgorithm();

            foreach (var file in patchFiles)
            {
                if (!file.FullName.StartsWith(patchPrefix, PathComparison))
                {
                    GeneralTracer.Warn($"CopyUnknownFiles: file {file.FullName} is outside patch directory {patchPath}, skipping.");
                    continue;
                }

                var relativePart = file.FullName.Substring(patchPrefix.Length);
                var extensionName = Path.GetExtension(relativePart);
                // Only patch-system files are excluded. Business content has no extension
                // blacklist: a new .json/.pdb/.zip has no existing base file a patch could
                // target, so this copy is its only delivery path.
                if (extensionName.Equals(PatchExtension, StringComparison.OrdinalIgnoreCase)) continue;
                if (file.Name.Equals(DeleteListFileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (file.Name.Equals(BundleFileName, StringComparison.OrdinalIgnoreCase)) continue;

                var targetPath = Path.Combine(appPath, relativePart);

                // Skip unchanged files; copy missing or content-differing ones.
                if (File.Exists(targetPath))
                {
                    try
                    {
                        if (string.Equals(hashAlgorithm.ComputeHash(targetPath),
                                hashAlgorithm.ComputeHash(file.FullName), StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    catch (Exception ex)
                    {
                        GeneralTracer.Warn($"CopyUnknownFiles: could not hash '{targetPath}', replacing it. {ex.Message}");
                    }
                }

                var parentFolder = Directory.GetParent(targetPath);
                if (parentFolder is { Exists: false })
                    parentFolder.Create();

                // Atomic replace via temp file, same strategy as ApplyPatch.
                // Avoids file-in-use errors when the process just exited.
                var safeName = relativePart.Replace(Path.DirectorySeparatorChar, '_');
                var tempPath = Path.Combine(appPath, $"{Path.GetRandomFileName()}_{safeName}");
                File.Copy(file.FullName, tempPath, true);

                // Use File.Replace for atomic overwrite (handles locked targets gracefully)
                if (File.Exists(targetPath))
                {
                    File.SetAttributes(targetPath, FileAttributes.Normal);
                    File.Replace(tempPath, targetPath, null, true);
                }
                else
                {
                    File.Move(tempPath, targetPath);
                }
            }

            if (Directory.Exists(patchPath))
                StorageManager.DeleteDirectory(patchPath);
        });
    }

    /// <summary>
    /// Computes the temporary subdirectory path in the patch output directory for a given target file.
    /// </summary>
    /// <param name="file">The file node currently being processed.</param>
    /// <param name="targetPath">The target (new version) directory path.</param>
    /// <param name="patchPath">The patch output directory path.</param>
    /// <returns>The full path to the file's temporary subdirectory. If the file is at the root of the target directory, returns the patch directory path.</returns>
    /// <remarks>
    /// This method computes the relative path by replacing the target directory portion of the file's full path
    /// with the patch directory portion. If the directory does not exist, it is created automatically.
    /// This preserves the directory structure in the patch output directory to match the target directory.
    /// </remarks>
    private static string GetTempDirectory(FileNode file, string targetPath, string patchPath)
    {
        // Derive the mirror subdirectory path-segment-wise. The previous implementation
        // used string.Replace(fileName, ""), which also truncated an ancestor directory
        // whose name contained the file name (e.g. "foo.dll-backup\foo.dll").
        var prefix = targetPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string relativeDir = string.Empty;
        if (file.FullName.StartsWith(prefix, PathComparison))
        {
            var relative = file.FullName.Substring(prefix.Length);
            relativeDir = Path.GetDirectoryName(relative) ?? string.Empty;
        }
        var tempDir = string.IsNullOrEmpty(relativeDir) ? patchPath : Path.Combine(patchPath, relativeDir);
        Directory.CreateDirectory(tempDir);
        return tempDir;
    }

    /// <summary>
    /// Validates that the input directories exist and are not null or empty.
    /// </summary>
    /// <param name="sourcePath">The source (old version) directory path.</param>
    /// <param name="targetPath">The target (new version) directory path.</param>
    /// <param name="patchPath">The patch output directory path.</param>
    /// <exception cref="ArgumentNullException">Thrown when any path is <c>null</c> or whitespace.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown when the source directory or target directory does not exist.</exception>
    /// <remarks>
    /// This validation is called only at the start of <see cref="CleanAsync"/>. It ensures that all required
    /// input directories are ready, preventing failures due to invalid paths during execution.
    /// </remarks>
    private static void ValidateDirectories(string sourcePath, string targetPath, string patchPath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) throw new ArgumentNullException(nameof(sourcePath));
        if (string.IsNullOrWhiteSpace(targetPath)) throw new ArgumentNullException(nameof(targetPath));
        if (string.IsNullOrWhiteSpace(patchPath)) throw new ArgumentNullException(nameof(patchPath));

        if (!Directory.Exists(sourcePath))
            throw new DirectoryNotFoundException($"Source directory not found: {sourcePath}");
        if (!Directory.Exists(targetPath))
            throw new DirectoryNotFoundException($"Target directory not found: {targetPath}");
    }

    /// <summary>
    /// Validates that both source and target files do not exceed the configured <see cref="DiffPipelineOptions.MaxInputFileSize"/>.
    /// The BSDIFF algorithm loads entire files into memory, so this guard prevents <see cref="OutOfMemoryException"/>
    /// when processing oversized files.
    /// </summary>
    private void ValidateFileSize(string oldFilePath, string newFilePath)
    {
        if (_options.MaxInputFileSize <= 0) return;

        var oldInfo = new FileInfo(oldFilePath);
        if (oldInfo.Length > _options.MaxInputFileSize)
            throw new InvalidOperationException(
                $"File too large for binary differ: {oldFilePath} ({oldInfo.Length} bytes > {_options.MaxInputFileSize} bytes limit). " +
                $"Increase {nameof(DiffPipelineOptions.MaxInputFileSize)} or switch to a streaming differ.");

        var newInfo = new FileInfo(newFilePath);
        if (newInfo.Length > _options.MaxInputFileSize)
            throw new InvalidOperationException(
                $"File too large for binary differ: {newFilePath} ({newInfo.Length} bytes > {_options.MaxInputFileSize} bytes limit). " +
                $"Increase {nameof(DiffPipelineOptions.MaxInputFileSize)} or switch to a streaming differ.");
    }
}
