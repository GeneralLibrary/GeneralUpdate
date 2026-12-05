using System.Runtime.InteropServices;
using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Core.Execution;
using GeneralUpdate.Drivelution.Core.Network;
using GeneralUpdate.Drivelution.Windows.Implementation;
using GeneralUpdate.Drivelution.Linux.Implementation;

namespace GeneralUpdate.Drivelution.Core;

/// <summary>
/// 驱动更新器工厂类 - 自动检测平台并创建相应的实现（Windows / Linux）
/// Driver updater factory - Automatically detects platform and creates appropriate implementation
/// </summary>
public static class DrivelutionFactory
{
    /// <summary>
    /// 创建适合当前平台的驱动更新器
    /// Creates a driver updater suitable for the current platform
    /// </summary>
    /// <param name="options">配置选项（可选）/ Configuration options (optional)</param>
    /// <returns>平台特定的驱动更新器实现 / Platform-specific driver updater implementation</returns>
    /// <exception cref="PlatformNotSupportedException">当前平台不支持时抛出（支持 Windows、Linux）/ Thrown when current platform is not supported (Windows and Linux are supported)</exception>
    public static IGeneralDrivelution Create(DrivelutionOptions? options = null)
    {
        var downloader = new HttpNetworkDownloader(options?.NetworkProxy ?? string.Empty);

        // Detect platform and create appropriate implementation
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            GeneralTracer.Info("Detected Windows platform, creating WindowsGeneralDrivelution");
            var validator = new WindowsDriverValidator();
            var backup = new WindowsDriverBackup();
            var commandRunner = new CommandRunner();
            return new WindowsGeneralDrivelution(validator, backup, commandRunner, options, downloader);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            GeneralTracer.Info("Detected Linux platform, creating LinuxGeneralDrivelution");
            var validator = new LinuxDriverValidator(new CommandRunner(), options);
            var backup = new LinuxDriverBackup();
            var commandRunner = new CommandRunner();
            return new LinuxGeneralDrivelution(validator, backup, commandRunner, options, downloader);
        }
        else
        {
            var osDescription = RuntimeInformation.OSDescription;
            GeneralTracer.Error($"Unsupported platform detected: {osDescription}");
            throw new PlatformNotSupportedException(
                $"Current platform '{osDescription}' is not supported. " +
                "Supported platforms: Windows, Linux.");
        }
    }

    /// <summary>
    /// 创建适合当前平台的驱动验证器
    /// Creates a driver validator suitable for the current platform
    /// </summary>
    /// <returns>平台特定的驱动验证器实现 / Platform-specific driver validator implementation</returns>
    public static IDriverValidator CreateValidator(DrivelutionOptions? options = null)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return new WindowsDriverValidator();
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return new LinuxDriverValidator(new CommandRunner(), options);
        }
        else
        {
            throw new PlatformNotSupportedException($"Platform not supported: {RuntimeInformation.OSDescription}");
        }
    }

    /// <summary>
    /// 创建适合当前平台的驱动备份管理器
    /// Creates a driver backup manager suitable for the current platform
    /// </summary>
    /// <returns>平台特定的驱动备份实现 / Platform-specific driver backup implementation</returns>
    public static IDriverBackup CreateBackup()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return new WindowsDriverBackup();
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return new LinuxDriverBackup();
        }
        else
        {
            throw new PlatformNotSupportedException($"Platform not supported: {RuntimeInformation.OSDescription}");
        }
    }

    /// <summary>
    /// 获取当前平台名称
    /// Gets the current platform name
    /// </summary>
    /// <returns>平台名称 / Platform name</returns>
    public static string GetCurrentPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return "Windows";
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return "Linux";
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return "MacOS";
        else
            return "Unknown";
    }

    /// <summary>
    /// 检查当前平台是否支持（Windows / Linux；macOS 已不再支持）
    /// Checks if the current platform is supported (Windows / Linux; macOS is no longer supported)
    /// </summary>
    /// <returns>是否支持 / Whether supported</returns>
    public static bool IsPlatformSupported()
    {
        return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
               RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
    }
}
