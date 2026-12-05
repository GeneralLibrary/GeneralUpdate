using System.Runtime.Versioning;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Core.Utilities;

namespace GeneralUpdate.Drivelution.Windows.Implementation;

/// <summary>
/// Windows驱动备份实现：备份整个驱动包目录（INF 及其所在目录下的全部文件，含子目录中的 .sys/.cat/.dll 等），
/// 回滚时由平台回滚逻辑配合 pnputil 重新安装备份包。
/// Windows driver backup: copies the whole driver package directory (the INF plus every file
/// and subdirectory next to it); rollback reinstalls the backed-up package via pnputil.
/// </summary>
[SupportedOSPlatform("windows")]
public class WindowsDriverBackup : IDriverBackup
{
    public WindowsDriverBackup()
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

            // An INF on its own cannot reinstall a driver: the package around it is backed up.
            var packageRoot = DriverBackupFiles.GetPackageRoot(sourcePath);
            DriverBackupFiles.EnsureBackupIsSeparate(backupPath, packageRoot);
            Directory.CreateDirectory(backupPath);

            var files = await DriverBackupFiles.CopyTreeAsync(packageRoot, backupPath, cancellationToken);
            GeneralTracer.Info($"Driver backup completed successfully: {backupPath} ({files} file(s))");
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

            GeneralTracer.Info("Driver restore completed successfully");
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
        GeneralTracer.Info($"Deleting backup: {backupPath}");

        return await Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(backupPath))
                {
                    Directory.Delete(backupPath, recursive: true);
                    GeneralTracer.Info("Backup deleted successfully");
                    return true;
                }

                if (File.Exists(backupPath))
                {
                    File.Delete(backupPath);
                    GeneralTracer.Info("Backup deleted successfully");
                    return true;
                }

                GeneralTracer.Warn($"Backup not found: {backupPath}");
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
