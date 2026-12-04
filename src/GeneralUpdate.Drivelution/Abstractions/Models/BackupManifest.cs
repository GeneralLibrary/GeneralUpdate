namespace GeneralUpdate.Drivelution.Abstractions.Models;

/// <summary>
/// 备份清单：描述一次驱动备份的完整内容，随备份一起写入 backup_manifest.json。
/// 回滚与备份清理都以清单为准。
/// Backup manifest describing one driver backup; written as backup_manifest.json next to the
/// backup. Rollback and backup maintenance both rely on it.
/// </summary>
public class BackupManifest
{
    /// <summary>
    /// 驱动名称
    /// Driver name
    /// </summary>
    public string DriverName { get; set; } = string.Empty;

    /// <summary>
    /// 备份时的驱动版本
    /// Driver version at backup time
    /// </summary>
    public string DriverVersion { get; set; } = string.Empty;

    /// <summary>
    /// 备份来源（installed=驱动仓库中已安装包的导出；package=本地包目录/文件拷贝）
    /// Backup source (installed=exported from the driver store; package=copy of the local package)
    /// </summary>
    public string Source { get; set; } = SourcePackage;

    /// <summary>
    /// “来源=本地包”常量 / Constant for <see cref="Source"/>: local package copy
    /// </summary>
    public const string SourcePackage = "package";

    /// <summary>
    /// “来源=已安装驱动导出”常量 / Constant for <see cref="Source"/>: exported installed driver
    /// </summary>
    public const string SourceInstalled = "installed";

    /// <summary>
    /// 备份时间（UTC）
    /// Backup creation time (UTC)
    /// </summary>
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// 被替换的驱动原始文件路径
    /// Original file path of the driver that was replaced
    /// </summary>
    public string OriginalFilePath { get; set; } = string.Empty;

    /// <summary>
    /// 平台（Windows / Linux）
    /// Platform (Windows / Linux)
    /// </summary>
    public string Platform { get; set; } = string.Empty;

    /// <summary>
    /// 备份包含的文件清单（相对备份目录的路径 + 哈希）
    /// Files contained in the backup (paths relative to the backup directory + hashes)
    /// </summary>
    public List<BackupFileEntry> Files { get; set; } = new();

    /// <summary>
    /// 备份所在目录（加载时填充，不参与序列化也可）
    /// Directory holding this backup (filled when loaded)
    /// </summary>
    public string BackupDirectory { get; set; } = string.Empty;

    /// <summary>
    /// 备份清单文件名 / Manifest file name
    /// </summary>
    public const string ManifestFileName = "backup_manifest.json";
}

/// <summary>
/// 备份中的单个文件条目
/// Single file entry inside a backup
/// </summary>
public class BackupFileEntry
{
    /// <summary>
    /// 相对备份目录的路径
    /// Path relative to the backup directory
    /// </summary>
    public string RelativePath { get; set; } = string.Empty;

    /// <summary>
    /// 文件 SHA256（小写十六进制）
    /// File SHA256 (lowercase hex)
    /// </summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>
    /// 文件大小（字节）
    /// File size in bytes
    /// </summary>
    public long Size { get; set; }
}
