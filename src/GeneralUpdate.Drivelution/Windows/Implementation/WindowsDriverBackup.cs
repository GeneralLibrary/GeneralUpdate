using System.Runtime.Versioning;
using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Core.Utilities;

namespace GeneralUpdate.Drivelution.Windows.Implementation;

/// <summary>
/// Windows驱动备份实现：备份驱动包目录（INF 及其同级的 .sys/.cat/.dll 等全部文件），
/// 回滚时由平台回滚逻辑配合 pnputil 重新安装备份包。
/// Windows driver backup: copies the whole driver package directory (the INF plus sibling
/// .sys/.cat/.dll files); rollback reinstalls the backed-up package via pnputil.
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
        GeneralTracer.Info($"Backing up driver from {sourcePath} to {backupPath}");

        try
        {
            var sourceExists = File.Exists(sourcePath) || Directory.Exists(sourcePath);
            if (!sourceExists)
            {
                throw new FileNotFoundException($"Source file not found: {sourcePath}");
            }

            // Ensure backup directory exists
            Directory.CreateDirectory(backupPath);

            if (Directory.Exists(sourcePath))
            {
                // Whole package directory — copy recursively.
                await Task.Run(() => CopyDirectory(sourcePath, backupPath), cancellationToken);
            }
            else
            {
                // Single file: when the source is an INF, pull in its package siblings too —
                // an INF alone cannot reinstall a driver.
                var sourceDir = Path.GetDirectoryName(Path.GetFullPath(sourcePath))!;
                var sourceFile = Path.GetFileName(sourcePath);

                foreach (var file in Directory.GetFiles(sourceDir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(file);
                    File.Copy(file, Path.Combine(backupPath, name), overwrite: true);
                }

                if (!File.Exists(Path.Combine(backupPath, sourceFile)))
                {
                    File.Copy(sourcePath, Path.Combine(backupPath, sourceFile), overwrite: true);
                }
            }

            GeneralTracer.Info($"Driver backup completed successfully: {backupPath}");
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
        GeneralTracer.Info($"Restoring driver from {backupPath} to {targetPath}");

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
                GeneralTracer.Info($"Created target directory: {targetDir}");
            }

            // Backup existing target file if it exists
            if (File.Exists(targetPath))
            {
                var tempBackup = $"{targetPath}.old";
                File.Move(targetPath, tempBackup, true);
                GeneralTracer.Info($"Moved existing file to temporary backup: {tempBackup}");
            }

            // Copy backup file to target location
            using (var sourceStream = new FileStream(backupPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true))
            using (var destinationStream = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            {
                await sourceStream.CopyToAsync(destinationStream, cancellationToken);
            }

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
