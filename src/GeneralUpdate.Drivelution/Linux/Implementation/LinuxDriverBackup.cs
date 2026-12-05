using System.Runtime.Versioning;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Core.Utilities;

namespace GeneralUpdate.Drivelution.Linux.Implementation;

/// <summary>
/// Linux驱动备份实现：备份驱动包（.deb/.rpm 单文件；.ko 及其所在目录下全部文件，含子目录；或 DKMS 源码树）。
/// Linux driver backup: copies the driver package — a .deb/.rpm file as it is, a kernel module
/// together with every file and subdirectory next to it, or a DKMS source tree.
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
        GeneralTracer.Info($"Backing up driver package of {sourcePath} to {backupPath}");

        try
        {
            if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
            {
                throw new DriverBackupException($"Failed to backup driver: source not found: {sourcePath}") { CanRetry = false };
            }

            // A .deb/.rpm package installs on its own: it is backed up as the single file it is.
            var isPackageFile = !Directory.Exists(sourcePath)
                                && Path.GetExtension(sourcePath).ToLowerInvariant() is ".deb" or ".rpm";
            if (isPackageFile)
            {
                await DriverBackupFiles.CopyFileAsync(
                    sourcePath, Path.Combine(backupPath, Path.GetFileName(sourcePath)), cancellationToken);
                GeneralTracer.Info($"Backup completed: {backupPath} ({Path.GetFileName(sourcePath)})");
                return true;
            }

            // A kernel module is loaded with the files it ships with, a source tree needs all of
            // itself: the package around the source is backed up.
            var packageRoot = DriverBackupFiles.GetPackageRoot(sourcePath);
            DriverBackupFiles.EnsureBackupIsSeparate(backupPath, packageRoot);
            var files = await DriverBackupFiles.CopyTreeAsync(packageRoot, backupPath, cancellationToken);
            GeneralTracer.Info($"Backup completed: {backupPath} ({files} file(s))");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DriverBackupException)
        {
            // Already what callers expect; a configuration error keeps its non-retryable verdict.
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
        GeneralTracer.Info($"Restoring driver from {backupPath} to {targetPath}");

        try
        {
            await DriverBackupFiles.RestoreAsync(backupPath, targetPath, cancellationToken);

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
}
