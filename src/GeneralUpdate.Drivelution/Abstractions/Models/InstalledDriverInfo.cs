namespace GeneralUpdate.Drivelution.Abstractions.Models;

/// <summary>
/// 已安装驱动信息（由 GetInstalledDriversAsync 返回）
/// Installed driver information (returned by GetInstalledDriversAsync)
/// </summary>
public class InstalledDriverInfo
{
    /// <summary>
    /// 驱动名称（Windows=INF 原始名（不含扩展名）；Linux=内核模块名）
    /// Driver name (Windows=original INF name without extension; Linux=kernel module name)
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// 发布名（Windows=oemXX.inf；Linux 为空）
    /// Published name (Windows=oemXX.inf; empty on Linux)
    /// </summary>
    public string PublishedName { get; set; } = string.Empty;

    /// <summary>
    /// 提供者（如厂商名）
    /// Provider (e.g. vendor name)
    /// </summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>
    /// 驱动版本（尽量为 SemVer 兼容字符串）
    /// Driver version (SemVer-compatible when possible)
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// 设备类别
    /// Device class
    /// </summary>
    public string ClassName { get; set; } = string.Empty;

    /// <summary>
    /// 签名者
    /// Signer
    /// </summary>
    public string SignerName { get; set; } = string.Empty;

    /// <summary>
    /// 驱动文件路径
    /// Driver file path
    /// </summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>
    /// 驱动日期（解析失败时为 null）
    /// Driver date (null when unparseable)
    /// </summary>
    public DateTime? Date { get; set; }

    /// <summary>
    /// 原始日期文本（供本地化输出排查）
    /// Raw date text as reported by the system
    /// </summary>
    public string RawDate { get; set; } = string.Empty;

    /// <summary>
    /// 设备状态（仅 /enum-devices 枚举设备时填充，如 Started/Error；含问题码）
    /// Device status (populated only by /enum-devices listings, e.g. Started/Error; includes problem codes)
    /// </summary>
    public string Status { get; set; } = string.Empty;

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Name} v{Version}{(string.IsNullOrEmpty(PublishedName) ? string.Empty : $" ({PublishedName})")}";
}
