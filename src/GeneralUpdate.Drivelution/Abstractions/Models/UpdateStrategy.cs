namespace GeneralUpdate.Drivelution.Abstractions.Models;

/// <summary>
/// 更新策略模型
/// Update strategy model
/// </summary>
public class UpdateStrategy
{
    /// <summary>
    /// 更新模式（Full=无条件安装；Incremental=先与已安装驱动做版本比较，不比已装版本新则跳过）
    /// Update mode (Full=always install; Incremental=compare with installed driver version and skip when not newer)
    /// </summary>
    public UpdateMode Mode { get; set; } = UpdateMode.Full;

    /// <summary>
    /// 是否强制更新（强制更新期间不响应用户取消令牌；超时仍然生效）
    /// Force update (user cancellation is ignored while running; timeout still applies)
    /// </summary>
    public bool ForceUpdate { get; set; } = false;

    /// <summary>
    /// 是否需要备份
    /// Whether backup is required
    /// </summary>
    public bool RequireBackup { get; set; } = true;

    /// <summary>
    /// 备份路径（目录；为空时回落到 DrivelutionOptions.DefaultBackupPath）
    /// Backup root directory (empty = fall back to DrivelutionOptions.DefaultBackupPath)
    /// </summary>
    public string BackupPath { get; set; } = string.Empty;

    /// <summary>
    /// 失败重试次数（0 = 使用 DrivelutionOptions.DefaultRetryCount）
    /// Retry count on failure (0 = use DrivelutionOptions.DefaultRetryCount)
    /// </summary>
    public int RetryCount { get; set; } = 0;

    /// <summary>
    /// 重试间隔（秒；0 = 使用 DrivelutionOptions.DefaultRetryIntervalSeconds）
    /// Retry interval in seconds (0 = use DrivelutionOptions.DefaultRetryIntervalSeconds)
    /// </summary>
    public int RetryIntervalSeconds { get; set; } = 0;

    /// <summary>
    /// 更新优先级（用于分批更新：BatchUpdate 时按优先级从高到低排序）
    /// Update priority (BatchUpdate processes higher priority first)
    /// </summary>
    public int Priority { get; set; } = 0;

    /// <summary>
    /// 更新完成后是否需要重启
    /// Whether restart is required after update
    /// </summary>
    public RestartMode RestartMode { get; set; } = RestartMode.Prompt;

    /// <summary>
    /// 是否跳过签名验证（仅调试会话中生效，见 DrivelutionOptions.DebugModeSkipSignature）
    /// Skip signature validation (only honored inside a debug session, see DrivelutionOptions.DebugModeSkipSignature)
    /// </summary>
    public bool SkipSignatureValidation { get; set; } = false;

    /// <summary>
    /// 是否跳过哈希验证（仅调试会话中生效，见 DrivelutionOptions.DebugModeSkipHash）
    /// Skip hash validation (only honored inside a debug session, see DrivelutionOptions.DebugModeSkipHash)
    /// </summary>
    public bool SkipHashValidation { get; set; } = false;

    /// <summary>
    /// 超时时间（秒；0 = 使用 DrivelutionOptions.DefaultTimeoutSeconds）
    /// Timeout in seconds (0 = use DrivelutionOptions.DefaultTimeoutSeconds)
    /// </summary>
    public int TimeoutSeconds { get; set; } = 0;

    /// <summary>
    /// 演练模式：只执行权限/兼容性/签名/哈希/版本检查，不做任何系统变更
    /// Dry run: runs permission/compatibility/signature/hash/version checks only, no system changes
    /// </summary>
    public bool DryRun { get; set; } = false;

    /// <summary>
    /// 安装后验证失败时是否判定更新失败并触发回滚（默认 false：仅记录警告）
    /// Whether a failed post-install verification fails the update and triggers rollback
    /// (default false: only a warning is logged)
    /// </summary>
    public bool FailOnVerificationFailure { get; set; } = false;

    /// <summary>
    /// 并行批更新时的最大并发数（Parallel 模式生效；1 等价于顺序执行。驱动安装涉及全局锁，默认保守）
    /// Max concurrency for parallel batch updates (Parallel mode; 1 = sequential. Driver installs
    /// contend on global locks, so the default is conservative)
    /// </summary>
    public int MaxDegreeOfParallelism { get; set; } = 1;
}

/// <summary>
/// 更新模式枚举
/// Update mode enumeration
/// </summary>
public enum UpdateMode
{
    /// <summary>全量更新（不做版本比较）/ Full update (no version comparison)</summary>
    Full,
    /// <summary>增量更新（与已安装版本比较，不更新则跳过）/ Incremental update (compare with installed version, skip when not newer)</summary>
    Incremental
}

/// <summary>
/// 重启模式枚举
/// Restart mode enumeration
/// </summary>
public enum RestartMode
{
    /// <summary>不需要重启 / No restart required</summary>
    None,
    /// <summary>提示用户重启（通过 RestartPromptCallback 回调，结果记录在 UpdateResult.RestartRequired）/ Prompt user to restart (via RestartPromptCallback; outcome recorded in UpdateResult.RestartRequired)</summary>
    Prompt,
    /// <summary>延迟重启 / Delayed restart</summary>
    Delayed,
    /// <summary>立即重启 / Immediate restart</summary>
    Immediate
}
