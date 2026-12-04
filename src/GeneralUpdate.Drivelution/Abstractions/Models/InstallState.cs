namespace GeneralUpdate.Drivelution.Abstractions.Models;

/// <summary>
/// 安装状态快照：安装步骤成功后写入备份目录（install_state.json），
/// 回滚时用它精确定位刚安装的驱动包，避免按名字匹配误删。
/// Install-state snapshot: written by the install step into the backup directory
/// (install_state.json) so rollback can target exactly the package that was installed.
/// </summary>
public class InstallState
{
    /// <summary>
    /// 安装状态文件名 / Install state file name
    /// </summary>
    public const string InstallStateFileName = "install_state.json";

    /// <summary>
    /// 新安装的驱动包发布名（Windows: oemXX.inf）
    /// Published name of the newly installed package (Windows: oemXX.inf)
    /// </summary>
    public string PublishedName { get; set; } = string.Empty;

    /// <summary>
    /// 原始 INF 名 / Original INF name
    /// </summary>
    public string OriginalName { get; set; } = string.Empty;

    /// <summary>
    /// Linux：内核版本（模块安装到 /lib/modules/{release}/updates）
    /// Linux: kernel release (module installed under /lib/modules/{release}/updates)
    /// </summary>
    public string KernelRelease { get; set; } = string.Empty;

    /// <summary>
    /// Linux：安装后的模块文件路径
    /// Linux: installed module file path
    /// </summary>
    public string ModuleTargetPath { get; set; } = string.Empty;

    /// <summary>
    /// DKMS 模块名（DKMS 安装时填充）
    /// DKMS module name (set for DKMS installs)
    /// </summary>
    public string DkmsModule { get; set; } = string.Empty;

    /// <summary>
    /// DKMS 模块版本
    /// DKMS module version
    /// </summary>
    public string DkmsVersion { get; set; } = string.Empty;

    /// <summary>
    /// 安装时间（UTC）
    /// Installation time (UTC)
    /// </summary>
    public DateTime InstalledAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// 平台（Windows / Linux）
    /// Platform (Windows / Linux)
    /// </summary>
    public string Platform { get; set; } = string.Empty;
}
