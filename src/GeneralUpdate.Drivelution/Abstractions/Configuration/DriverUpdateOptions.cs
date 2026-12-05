namespace GeneralUpdate.Drivelution.Abstractions.Configuration;

/// <summary>
/// 驱动更新配置选项
/// Driver update configuration options
/// </summary>
public class DrivelutionOptions
{
    /// <summary>
    /// 默认备份路径（UpdateStrategy.BackupPath 为空时使用）
    /// Default backup root (used when UpdateStrategy.BackupPath is empty)
    /// </summary>
    public string DefaultBackupPath { get; set; } = "./DriverBackups";

    /// <summary>
    /// 下载保存目录（Download 步骤将驱动包下载到这里）
    /// Download directory (the Download step stores driver packages here)
    /// </summary>
    public string DownloadDirectory { get; set; } = "./DriverDownloads";

    /// <summary>
    /// 默认重试次数（UpdateStrategy.RetryCount 为 0 时使用）
    /// Default retry count (used when UpdateStrategy.RetryCount is 0)
    /// </summary>
    public int DefaultRetryCount { get; set; } = 3;

    /// <summary>
    /// 默认重试间隔（秒）
    /// Default retry interval (seconds)
    /// </summary>
    public int DefaultRetryIntervalSeconds { get; set; } = 5;

    /// <summary>
    /// 默认超时时间（秒）
    /// Default timeout (seconds)
    /// </summary>
    public int DefaultTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// 重试时是否使用指数退避（每次重试延迟翻倍）
    /// Whether to use exponential backoff for retries (doubles delay each retry)
    /// </summary>
    public bool UseExponentialBackoff { get; set; } = false;

    /// <summary>
    /// 指数退避时是否叠加随机抖动（避免重试风暴；仅 UseExponentialBackoff=true 时生效）
    /// Whether to add random jitter to exponential backoff (only effective with UseExponentialBackoff=true)
    /// </summary>
    public bool UseRetryJitter { get; set; } = false;

    /// <summary>
    /// 允许在调试会话中跳过签名验证（需同时满足：策略 SkipSignatureValidation=true 且当前处于调试器下，否则忽略并记录警告）
    /// Allows skipping signature validation in a debug session (requires strategy.SkipSignatureValidation AND an attached debugger; otherwise ignored with a warning)
    /// </summary>
    public bool DebugModeSkipSignature { get; set; } = false;

    /// <summary>
    /// 允许在调试会话中跳过哈希验证（需同时满足：策略 SkipHashValidation=true 且当前处于调试器下，否则忽略并记录警告）
    /// Allows skipping hash validation in a debug session (requires strategy.SkipHashValidation AND an attached debugger; otherwise ignored with a warning)
    /// </summary>
    public bool DebugModeSkipHash { get; set; } = false;

    /// <summary>
    /// 权限校验失败时是否强制终止（true=管道失败；false=记录警告并继续尝试，由安装阶段给出最终结果）
    /// Force terminate on permission check failure (true=pipe fails; false=warn and continue, install stage gives the final verdict)
    /// </summary>
    public bool ForceTerminateOnPermissionFailure { get; set; } = true;

    /// <summary>
    /// 更新成功后是否自动清理旧备份（保留最近 BackupsToKeep 个）
    /// Auto cleanup old backups after a successful update (keep the most recent BackupsToKeep)
    /// </summary>
    public bool AutoCleanupBackups { get; set; } = true;

    /// <summary>
    /// 保留的备份数量
    /// Number of backups to keep
    /// </summary>
    public int BackupsToKeep { get; set; } = 5;

    /// <summary>
    /// 信任的证书指纹列表（Windows 签名验证时除发布者外额外接受这些指纹）
    /// Trusted certificate thumbprints (Windows signature validation additionally accepts these)
    /// </summary>
    public List<string> TrustedCertificateThumbprints { get; set; } = new();

    /// <summary>
    /// 信任的 GPG 公钥指纹或公钥文件路径（Linux 签名验证；40/16 位十六进制视为指纹做强校验）
    /// Trusted GPG key fingerprints or key file paths (Linux signature validation; 40/16-char hex values are treated as fingerprints for strict validation)
    /// </summary>
    public List<string> TrustedGpgKeys { get; set; } = new();

    /// <summary>
    /// 网络代理（下载用；如 http://127.0.0.1:1080、socks5://127.0.0.1:10808、socks5h://...；空=直连）
    /// Network proxy for downloads (e.g. http://127.0.0.1:1080, socks5://127.0.0.1:10808, socks5h://...; empty = direct)
    /// </summary>
    public string NetworkProxy { get; set; } = string.Empty;

    /// <summary>
    /// 重启回调：执行系统重启（参数为延迟秒数；返回是否已发起重启）。Immediate/Delayed 重启模式必须提供。
    /// Restart callback: performs the system restart (parameter = delay seconds; returns whether restart was initiated). Required for Immediate/Delayed restart modes.
    /// </summary>
    public Func<int, CancellationToken, Task<bool>>? RestartCallback { get; set; }

    /// <summary>
    /// 重启询问回调：询问用户是否重启（参数为提示消息；返回用户选择）。Prompt 重启模式使用；未配置时仅记录 RestartRequired。
    /// Restart prompt callback: asks the user whether to restart (parameter = prompt message; returns the user's choice). Used by Prompt restart mode; when absent only RestartRequired is recorded.
    /// </summary>
    public Func<string, Task<bool>>? RestartPromptCallback { get; set; }
}
