namespace GeneralUpdate.Drivelution.Abstractions;

/// <summary>
/// 驱动备份接口
/// Driver backup interface
/// </summary>
public interface IDriverBackup
{
    /// <summary>
    /// 异步备份驱动包。备份的单位是驱动包：源路径是目录时为该目录，是驱动文件（INF、内核模块等）时为它所在的目录，
    /// 整棵目录树被复制到备份目录中（Linux 的 .deb/.rpm 是自包含的，按单文件复制）。备份目录不能与驱动包目录相互包含。
    /// Backs up the driver package. The unit is the package: the directory <paramref name="sourcePath"/>
    /// names, or — for a driver file such as an INF or a kernel module — the directory holding it.
    /// The whole tree is copied into <paramref name="backupPath"/>, which must not overlap the
    /// package (a Linux .deb/.rpm file is self-contained and is copied as that single file).
    /// </summary>
    /// <param name="sourcePath">源路径 / Source path</param>
    /// <param name="backupPath">备份路径（目录）/ Backup directory</param>
    /// <param name="cancellationToken">取消令牌 / Cancellation token</param>
    /// <returns>备份结果 / Backup result</returns>
    /// <exception cref="Exceptions.DriverBackupException">
    /// 源不存在，或备份目录与驱动包目录重叠时抛出（两者均不可重试）/ The source is missing, or the
    /// backup directory overlaps the package (neither is retryable).
    /// </exception>
    Task<bool> BackupAsync(string sourcePath, string backupPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// 异步恢复驱动。备份目录中的内容被放回目标：目标是目录时恢复整棵包树；目标是文件时恢复该文件的备份副本。
    /// 旧版本产生的单文件备份按文件恢复。确定要写什么之前不会改动目标；目标文件被移到“.old”后若复制失败，会放回原处。
    /// Restores a backup to <paramref name="targetPath"/>: a directory target receives the package
    /// tree, a file target receives the backup's copy of that file, and a single-file backup made
    /// by an older version is restored as a file. Nothing at the target is touched before it is
    /// established what goes there, and a target moved aside as ".old" is put back when the copy fails.
    /// </summary>
    /// <param name="backupPath">备份路径 / Backup path</param>
    /// <param name="targetPath">目标路径 / Target path</param>
    /// <param name="cancellationToken">取消令牌 / Cancellation token</param>
    /// <returns>恢复结果 / Restore result</returns>
    /// <exception cref="Exceptions.DriverRollbackException">
    /// 备份不存在、没有可恢复的文件，或恢复失败时抛出 / The backup is missing, holds nothing to
    /// restore, or the restore failed.
    /// </exception>
    Task<bool> RestoreAsync(string backupPath, string targetPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// 异步删除备份
    /// Deletes backup asynchronously
    /// </summary>
    /// <param name="backupPath">备份路径 / Backup path</param>
    /// <param name="cancellationToken">取消令牌 / Cancellation token</param>
    /// <returns>删除结果 / Delete result</returns>
    Task<bool> DeleteBackupAsync(string backupPath, CancellationToken cancellationToken = default);
}
