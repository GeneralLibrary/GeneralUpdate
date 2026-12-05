using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Models;

namespace GeneralUpdate.Drivelution.Core.Pipeline;

/// <summary>
/// Mutable context object that flows through the driver update pipeline.
/// Carries driver information, strategy configuration, the accumulating result,
/// resolved options, and the progress reporter.
/// </summary>
public class PipelineContext
{
    /// <summary>
    /// Initializes a new pipeline context.
    /// </summary>
    /// <param name="driverInfo">Driver information for the update.</param>
    /// <param name="strategy">Update strategy configuration.</param>
    /// <param name="result">Accumulating update result (mutated by each step).</param>
    /// <param name="options">Resolved library options.</param>
    /// <param name="progress">Optional progress reporter for fine-grained progress (e.g. download).</param>
    public PipelineContext(
        DriverInfo driverInfo,
        UpdateStrategy strategy,
        UpdateResult result,
        DrivelutionOptions? options = null,
        IProgress<UpdateProgress>? progress = null)
    {
        DriverInfo = driverInfo ?? throw new ArgumentNullException(nameof(driverInfo));
        Strategy = strategy ?? throw new ArgumentNullException(nameof(strategy));
        Result = result ?? throw new ArgumentNullException(nameof(result));
        Options = options ?? new DrivelutionOptions();
        Progress = progress;
    }

    /// <summary>
    /// Driver information for the update.
    /// </summary>
    public DriverInfo DriverInfo { get; }

    /// <summary>
    /// Update strategy configuration.
    /// </summary>
    public UpdateStrategy Strategy { get; }

    /// <summary>
    /// Accumulating update result (mutated by each pipeline step).
    /// </summary>
    public UpdateResult Result { get; }

    /// <summary>
    /// Resolved library options (never null).
    /// </summary>
    public DrivelutionOptions Options { get; }

    /// <summary>
    /// Optional progress reporter for steps that have sub-progress (e.g. downloads).
    /// </summary>
    public IProgress<UpdateProgress>? Progress { get; }

    /// <summary>
    /// 平台钩子：把当前已安装的驱动导出到指定备份目录（Windows 用 pnputil /export-driver）。
    /// 返回 false 表示平台不支持或未找到已安装驱动，回退为本地包拷贝。由 BaseDriverUpdater 注入。
    /// Platform hook: exports the currently installed driver into the given backup directory
    /// (Windows uses pnputil /export-driver). Returns false when unsupported or not found; the
    /// pipeline then falls back to copying the local package. Injected by BaseDriverUpdater.
    /// </summary>
    public Func<DriverInfo, string, CancellationToken, Task<bool>>? BackupInstalledDriverHook { get; set; }

    /// <summary>
    /// Keeps the backup of this update safe from retention while the update runs, so that a
    /// rollback still finds it. Set by the backup step once the backup exists; disposed by
    /// <see cref="BaseDriverUpdater"/> when the update has ended, whatever its outcome.
    /// </summary>
    public IDisposable? BackupRetention { get; set; }

    /// <summary>
    /// Set when the install step begins: from there on an update has something to roll back.
    /// </summary>
    public bool InstallStarted { get; set; }

    /// <summary>
    /// A mutable bag of key-value pairs for steps to share intermediate data.
    /// Example: the backup step stores the backup path here, the rollback step reads it.
    /// </summary>
    public Dictionary<string, object?> Bag { get; } = new();
}
