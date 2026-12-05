using System.Diagnostics;
using System.Runtime.InteropServices;
using GeneralUpdate.Drivelution.Abstractions.Models;

namespace GeneralUpdate.Drivelution.Core.Utilities;

/// <summary>
/// 重启助手：执行重启的入口由调用方注入（回调），库本身不做交互（不读控制台、不弹窗）。
/// Restart helper: the actual restart is delegated to caller-supplied callbacks; the library
/// itself never interacts with the console or GUI.
/// </summary>
public static class RestartHelper
{
    /// <summary>
    /// 根据重启模式执行重启流程。
    /// 执行重启必须提供 <paramref name="restartCallback"/>；Prompt 模式必须提供 <paramref name="promptCallback"/>，
    /// 未提供时返回 false 并记录警告。
    /// </summary>
    /// <param name="mode">重启模式 / Restart mode</param>
    /// <param name="restartCallback">执行重启的回调（参数：延迟秒数）/ Restart callback (parameter: delay seconds)</param>
    /// <param name="promptCallback">询问用户的回调（参数：消息；返回用户选择）/ Prompt callback (parameter: message; returns user choice)</param>
    /// <param name="delaySeconds">延迟秒数（仅用于延迟重启）/ Delay seconds (Delayed mode only)</param>
    /// <param name="message">提示消息 / Prompt message</param>
    /// <param name="cancellationToken">取消令牌 / Cancellation token</param>
    /// <returns>是否已发起（或用户确认）重启 / Whether a restart was initiated (or confirmed by the user)</returns>
    public static async Task<bool> HandleRestartAsync(
        RestartMode mode,
        Func<int, CancellationToken, Task<bool>>? restartCallback,
        Func<string, Task<bool>>? promptCallback = null,
        int delaySeconds = 30,
        string message = "",
        CancellationToken cancellationToken = default)
    {
        switch (mode)
        {
            case RestartMode.None:
                return true;

            case RestartMode.Prompt:
                if (promptCallback is null)
                {
                    GeneralTracer.Warn("RestartHelper: Prompt restart requested but no prompt callback is configured.");
                    return false;
                }

                var promptMessage = string.IsNullOrWhiteSpace(message)
                    ? "Driver update requires a system restart to complete."
                    : message;

                return await promptCallback(promptMessage);

            case RestartMode.Delayed:
                if (restartCallback is null)
                {
                    GeneralTracer.Warn("RestartHelper: Delayed restart requested but no restart callback is configured.");
                    return false;
                }

                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
                return await restartCallback(delaySeconds, cancellationToken);

            case RestartMode.Immediate:
                if (restartCallback is null)
                {
                    GeneralTracer.Warn("RestartHelper: Immediate restart requested but no restart callback is configured.");
                    return false;
                }

                return await restartCallback(0, cancellationToken);

            default:
                return false;
        }
    }

    /// <summary>
    /// 异步重启系统（使用系统 shutdown 命令；一般应优先通过注入回调走 RestartHelper.HandleRestartAsync）
    /// Restarts the system via the platform shutdown command (prefer injected callbacks through
    /// <see cref="HandleRestartAsync"/> in application code)
    /// </summary>
    /// <returns>是否成功启动重启命令 / Whether the restart command was successfully initiated</returns>
    public static async Task<bool> RestartSystemAsync()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return await RunShutdownAsync("/r", "/t", "0");
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                return await RunShutdownAsync("-r", "now");
            }
            else
            {
                throw new PlatformNotSupportedException("Current platform is not supported for restart");
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Error($"RestartHelper: failed to restart system. {ex.Message}", ex);
            return false;
        }
    }

    private static async Task<bool> RunShutdownAsync(params string[] args)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "shutdown",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo);
        if (process == null)
            return false;

        await process.WaitForExitAsync();
        return process.ExitCode == 0;
    }

    /// <summary>
    /// 重启当前进程
    /// Restarts current process
    /// </summary>
    public static void RestartCurrentProcess()
    {
        var currentProcess = Process.GetCurrentProcess();
        var startInfo = new ProcessStartInfo
        {
            FileName = currentProcess.MainModule?.FileName ?? string.Empty,
            UseShellExecute = true
        };

        Process.Start(startInfo);
        Environment.Exit(0);
    }

    /// <summary>
    /// 检查是否需要重启
    /// Checks if restart is required
    /// </summary>
    /// <param name="mode">重启模式 / Restart mode</param>
    /// <returns>是否需要重启 / Whether restart is required</returns>
    public static bool IsRestartRequired(RestartMode mode)
    {
        return mode != RestartMode.None;
    }
}
