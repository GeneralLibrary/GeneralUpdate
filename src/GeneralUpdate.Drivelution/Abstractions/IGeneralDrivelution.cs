using GeneralUpdate.Drivelution.Abstractions.Models;

namespace GeneralUpdate.Drivelution.Abstractions;

/// <summary>
/// Core interface for driver updater
/// </summary>
public interface IGeneralDrivelution
{
    /// <summary>
    /// Raised when a pipeline step starts executing (parameter = step name).
    /// </summary>
    event Action<string>? OnStepStarted;

    /// <summary>
    /// Raised when a pipeline step completes successfully (parameter = step name).
    /// </summary>
    event Action<string>? OnStepCompleted;

    /// <summary>
    /// Raised when the entire update process completes.
    /// </summary>
    event Action<UpdateResult>? OnUpdateCompleted;

    /// <summary>
    /// Updates driver asynchronously
    /// </summary>
    /// <param name="driverInfo">Driver information</param>
    /// <param name="strategy">Update strategy</param>
    /// <param name="progress">Optional progress reporter for real-time status updates.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Update result</returns>
    Task<UpdateResult> UpdateAsync(
        DriverInfo driverInfo,
        UpdateStrategy strategy,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 仅当新版本比已安装版本新时才更新（等价于 Incremental 模式的便捷入口）
    /// Updates only when the new version is newer than the installed one (convenience entry for Incremental mode)
    /// </summary>
    /// <param name="driverInfo">Driver information</param>
    /// <param name="strategy">Update strategy (optional)</param>
    /// <param name="progress">Optional progress reporter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Update result (Status=Skipped when no newer version is available)</returns>
    Task<UpdateResult> UpdateIfNeededAsync(
        DriverInfo driverInfo,
        UpdateStrategy? strategy = null,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates driver asynchronously
    /// </summary>
    /// <param name="driverInfo">Driver information</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Validation result</returns>
    Task<bool> ValidateAsync(DriverInfo driverInfo, CancellationToken cancellationToken = default);

    /// <summary>
    /// Backs up driver asynchronously
    /// </summary>
    /// <param name="driverInfo">Driver information</param>
    /// <param name="backupPath">Backup path</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Backup result</returns>
    Task<bool> BackupAsync(DriverInfo driverInfo, string backupPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rolls back driver asynchronously
    /// </summary>
    /// <param name="backupPath">Backup path</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Rollback result</returns>
    Task<bool> RollbackAsync(string backupPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// 枚举当前系统已安装的驱动
    /// Enumerates drivers currently installed on the system
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Installed driver list.</returns>
    Task<List<InstalledDriverInfo>> GetInstalledDriversAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 列出备份根目录下的全部备份（读取 backup_manifest.json；无清单的目录会被跳过）
    /// Lists all backups under a backup root (reads backup_manifest.json; directories without one are skipped)
    /// </summary>
    /// <param name="backupRoot">备份根目录（空 = 使用配置默认值）/ Backup root (empty = configured default)</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>备份清单列表（按创建时间倒序）。</returns>
    Task<List<BackupManifest>> ListBackupsAsync(string? backupRoot = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// 清理旧备份：仅删除带清单的备份，保留最近 <paramref name="keep"/> 个（null = 使用 BackupsToKeep 配置）。
    /// Purges old backups: only manifest-backed ones are removed, keeping the most recent <paramref name="keep"/> (null = BackupsToKeep).
    /// </summary>
    /// <param name="backupRoot">备份根目录（空 = 使用配置默认值）/ Backup root (empty = configured default)</param>
    /// <param name="keep">保留数量 / Number of backups to keep</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>删除的备份数量。</returns>
    Task<int> PurgeBackupsAsync(string? backupRoot = null, int? keep = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads driver information from local directory
    /// </summary>
    /// <param name="directoryPath">Directory path</param>
    /// <param name="searchPattern">Search pattern (optional, e.g., "*.inf", "*.ko")</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of driver information</returns>
    Task<List<DriverInfo>> GetDriversFromDirectoryAsync(string directoryPath, string? searchPattern = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates multiple drivers in a batch operation.
    /// </summary>
    /// <param name="drivers">Drivers to update.</param>
    /// <param name="strategy">Update strategy applied to each driver.</param>
    /// <param name="mode">Execution mode: Sequential or Parallel (concurrency is capped by UpdateStrategy.MaxDegreeOfParallelism).</param>
    /// <param name="progress">Optional progress reporter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Aggregated batch result with per-driver outcomes.</returns>
    Task<BatchUpdateResult> BatchUpdateAsync(
        IEnumerable<DriverInfo> drivers,
        UpdateStrategy strategy,
        BatchMode mode = BatchMode.Sequential,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
