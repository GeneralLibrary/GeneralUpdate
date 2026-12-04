using System.Runtime.Versioning;
using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;

namespace GeneralUpdate.Drivelution.Linux.Implementation;

/// <summary>
/// Linux驱动备份实现：备份驱动包（.deb/.rpm 单文件；.ko 及其同目录配套文件）。
/// Linux driver backup: copies the driver package (single .deb/.rpm file, or a .ko plus its
/// sibling package files).
/// </summary>
[SupportedOSPlatform("linux")]
public class LinuxDriverBackup : IDriverBackup
{
    public LinuxDriverBackup()
    {
    }

    /// <inheritdoc/>
    public async Task<bool> BackupAsync(
        string sourcePath,
        string backupPath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
            {
                throw new FileNotFoundException($"Source not found: {sourcePath}");
            }

            Directory.CreateDirectory(backupPath);

            if (Directory.Exists(sourcePath))
            {
                await Task.Run(() => CopyDirectory(sourcePath, backupPath), cancellationToken);
                GeneralTracer.Info($"Backup completed: {backupPath}");
                return true;
            }

            var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (extension is ".deb" or ".rpm")
            {
                // Package files are self-contained.
                var target = Path.Combine(backupPath, Path.GetFileName(sourcePath));
                await CopyFileAsync(sourcePath, target, cancellationToken);
            }
            else
            {
                // Kernel module: copy the module plus sibling package files so the backup is
                // self-sufficient.
                var sourceDir = Path.GetDirectoryName(Path.GetFullPath(sourcePath))!;
                foreach (var file in Directory.GetFiles(sourceDir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var target = Path.Combine(backupPath, Path.GetFileName(file));
                    await CopyFileAsync(file, target, cancellationToken);
                }
            }

            GeneralTracer.Info($"Backup completed: {backupPath}");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("Failed to backup driver", ex);
            throw new DriverBackupException($"Failed to backup driver: {ex.Message}", ex);
        }
    }

    /// <inheritdoc/>
    public async Task<bool> RestoreAsync(
        string backupPath,
        string targetPath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(backupPath) && !Directory.Exists(backupPath))
            {
                throw new FileNotFoundException($"Backup not found: {backupPath}");
            }

            var targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDir) && !Directory.Exists(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }

            if (File.Exists(targetPath))
            {
                File.Move(targetPath, $"{targetPath}.old", true);
            }

            await CopyFileAsync(backupPath, targetPath, cancellationToken);

            GeneralTracer.Info("Restore completed");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("Failed to restore driver", ex);
            throw new DriverRollbackException($"Failed to restore driver: {ex.Message}", ex);
        }
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteBackupAsync(
        string backupPath,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(backupPath))
                {
                    Directory.Delete(backupPath, recursive: true);
                    return true;
                }

                if (File.Exists(backupPath))
                {
                    File.Delete(backupPath);
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                GeneralTracer.Error("Failed to delete backup", ex);
                return false;
            }
        }, cancellationToken);
    }

    private static async Task CopyFileAsync(string source, string target, CancellationToken cancellationToken)
    {
        await using var sourceStream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        await using var destinationStream = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        await sourceStream.CopyToAsync(destinationStream, cancellationToken);
    }

    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);

        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(dir, Path.Combine(targetDir, Path.GetFileName(dir)));
        }
    }
}
