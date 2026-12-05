using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Abstractions.Models;

namespace GeneralUpdate.Drivelution.Core.Utilities;

/// <summary>
/// The file operations behind <see cref="IDriverBackup"/>, shared by the platform implementations.
/// A backup is a copy of a driver package — the tree a driver file lives in, since an INF or a
/// kernel module is reinstalled together with what sits next to it — and a restore puts that copy
/// back where it came from.
/// </summary>
internal static class DriverBackupFiles
{
    /// <summary>
    /// What the pipeline stores at the top level of a backup directory besides the driver files.
    /// </summary>
    private static readonly HashSet<string> MetadataFiles = new(StringComparer.FromComparison(BackupPaths.Comparison))
    {
        BackupManifest.ManifestFileName,
        InstallState.InstallStateFileName
    };

    /// <summary>
    /// The root of the package a source path belongs to: the directory itself, or the directory
    /// that holds the file.
    /// </summary>
    public static string GetPackageRoot(string sourcePath) => Directory.Exists(sourcePath)
        ? Path.GetFullPath(sourcePath)
        : Path.GetDirectoryName(Path.GetFullPath(sourcePath))!;

    /// <summary>
    /// Rejects a backup directory that overlaps the package tree — inside it, or around it. A
    /// copy inside the tree enumerates its own output and grows until the disk or the path limit
    /// gives; a copy around the tree writes package files over their own directory. This is a
    /// configuration error, so it is not retryable.
    /// </summary>
    public static void EnsureBackupIsSeparate(string backupPath, string packageRoot)
    {
        if (BackupPaths.IsSameOrBeneath(backupPath, packageRoot) || BackupPaths.IsSameOrBeneath(packageRoot, backupPath))
        {
            throw new DriverBackupException(
                $"The backup directory '{backupPath}' overlaps the driver package '{packageRoot}': neither may contain the other. " +
                "Choose a backup location outside of the package.")
            {
                CanRetry = false
            };
        }
    }

    /// <summary>
    /// Copies every file beneath <paramref name="sourceRoot"/> to the same relative position
    /// beneath <paramref name="targetRoot"/>, replacing what exists there, and returns how many
    /// files were copied. <paramref name="skip"/> leaves out files by full path.
    /// </summary>
    public static Task<int> CopyTreeAsync(
        string sourceRoot,
        string targetRoot,
        CancellationToken cancellationToken,
        Func<string, bool>? skip = null)
    {
        var source = Path.GetFullPath(sourceRoot);
        var target = Path.GetFullPath(targetRoot);

        return Task.Run(() =>
        {
            var copied = 0;
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (skip?.Invoke(file) == true)
                    continue;

                var destination = Path.Combine(target, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                ReplaceFile(file, destination);
                copied++;
            }

            return copied;
        }, cancellationToken);
    }

    /// <summary>
    /// Copies one file into the backup directory, as the self-contained package it is.
    /// </summary>
    public static Task CopyFileAsync(string source, string target, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
            ReplaceFile(source, target);
        }, cancellationToken);

    /// <summary>
    /// Restores a backup to <paramref name="targetPath"/>. <paramref name="backupPath"/> is a
    /// directory — the form backups take, holding the package tree — or, for backups made by
    /// older versions, a single file. A directory target receives the tree; a file target
    /// receives the backup's copy of that file. Nothing at the target is touched before it is
    /// established what goes there.
    /// </summary>
    public static async Task RestoreAsync(string backupPath, string targetPath, CancellationToken cancellationToken)
    {
        // Absolute forms, so that the paths compared below match what the enumeration returns.
        backupPath = BackupPaths.Canonicalize(backupPath);
        var target = Path.GetFullPath(targetPath);

        if (Directory.Exists(backupPath))
        {
            if (Directory.Exists(target))
            {
                // The package directory as a whole; the pipeline's own metadata is not part of it.
                var restored = await CopyTreeAsync(backupPath, target, cancellationToken,
                    file => IsMetadata(file, backupPath));
                if (restored == 0)
                    throw new DriverRollbackException($"The backup '{backupPath}' holds no driver files to restore.");
                return;
            }

            // A file inside its package: the backup holds its copy at the top level.
            var copy = Path.Combine(backupPath, Path.GetFileName(target));
            if (!File.Exists(copy))
            {
                throw new DriverRollbackException(
                    $"The backup '{backupPath}' holds no copy of '{Path.GetFileName(target)}' for '{target}'.");
            }

            await ReplaceWithAsync(copy, target, cancellationToken);
            return;
        }

        if (File.Exists(backupPath))
        {
            await ReplaceWithAsync(backupPath, target, cancellationToken);
            return;
        }

        throw new FileNotFoundException($"Backup not found: {backupPath}");
    }

    private static bool IsMetadata(string file, string backupPath) =>
        string.Equals(Path.GetDirectoryName(file), backupPath, BackupPaths.Comparison)
        && MetadataFiles.Contains(Path.GetFileName(file));

    /// <summary>
    /// Puts a copy of <paramref name="source"/> at <paramref name="target"/>. An existing target
    /// is moved to "<c>.old</c>" first; when the copy then fails, the partial copy is removed and
    /// the previous file returns to its place.
    /// </summary>
    private static async Task ReplaceWithAsync(string source, string target, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        var previous = target + ".old";
        var hadTarget = File.Exists(target);
        if (hadTarget)
        {
            File.Move(target, previous, overwrite: true);
            GeneralTracer.Info($"Moved existing file to temporary backup: {previous}");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await input.CopyToAsync(output, cancellationToken);
        }
        catch
        {
            try
            {
                if (File.Exists(target))
                    File.Delete(target);
                if (hadTarget)
                    File.Move(previous, target);
            }
            catch (Exception cleanupFailure)
            {
                GeneralTracer.Error(
                    $"The previous file is still at '{previous}' and must be moved back to '{target}' by hand.", cleanupFailure);
            }

            throw;
        }
    }

    /// <summary>
    /// Copies a file over one that may exist: a read-only target refuses that on Windows.
    /// </summary>
    private static void ReplaceFile(string source, string target)
    {
        if (File.Exists(target))
            File.SetAttributes(target, FileAttributes.Normal);
        File.Copy(source, target, overwrite: true);
    }
}
