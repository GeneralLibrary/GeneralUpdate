using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Core.Execution;
using GeneralUpdate.Drivelution.Core.Network;
using GeneralUpdate.Drivelution.Windows.Implementation;
using GeneralUpdate.Drivelution.Linux.Implementation;

namespace GeneralUpdate.Drivelution.Core;

/// <summary>
/// Extension methods for registering Drivelution services in the DI container.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Drivelution driver update services for the current platform.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional configuration action for <see cref="DrivelutionOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <example>
    /// <code>
    /// // ASP.NET / Generic Host
    /// builder.Services.AddDrivelution();
    ///
    /// // With options
    /// builder.Services.AddDrivelution(options =>
    /// {
    ///     options.DefaultRetryCount = 5;
    ///     options.DefaultTimeoutSeconds = 600;
    /// });
    ///
    /// // Consumer
    /// public class MyService
    /// {
    ///     public MyService(IGeneralDrivelution updater) { ... }
    /// }
    /// </code>
    /// </example>
    public static IServiceCollection AddDrivelution(
        this IServiceCollection services,
        Action<DrivelutionOptions>? configure = null)
    {
        // Configuration
        var options = new DrivelutionOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);

        // Infrastructure
        services.AddSingleton<ICommandRunner, CommandRunner>();
        services.AddSingleton<INetworkDownloader>(sp =>
            new HttpNetworkDownloader(sp.GetRequiredService<DrivelutionOptions>().NetworkProxy));

        // Platform-specific registrations. Resolving IGeneralDrivelution also bridges
        // GeneralTracer to the application's ILoggerFactory when one is registered.
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IDriverValidator, WindowsDriverValidator>();
            services.AddSingleton<IDriverBackup, WindowsDriverBackup>();
            services.AddSingleton<IGeneralDrivelution>(sp =>
            {
                BridgeTracerToLogger(sp);
                return new WindowsGeneralDrivelution(
                    sp.GetRequiredService<IDriverValidator>(),
                    sp.GetRequiredService<IDriverBackup>(),
                    sp.GetRequiredService<ICommandRunner>(),
                    sp.GetRequiredService<DrivelutionOptions>(),
                    sp.GetService<INetworkDownloader>());
            });
        }
        else if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<IDriverValidator>(sp =>
                new LinuxDriverValidator(
                    sp.GetRequiredService<ICommandRunner>(),
                    sp.GetRequiredService<DrivelutionOptions>()));
            services.AddSingleton<IDriverBackup, LinuxDriverBackup>();
            services.AddSingleton<IGeneralDrivelution>(sp =>
            {
                BridgeTracerToLogger(sp);
                return new LinuxGeneralDrivelution(
                    sp.GetRequiredService<IDriverValidator>(),
                    sp.GetRequiredService<IDriverBackup>(),
                    sp.GetRequiredService<ICommandRunner>(),
                    sp.GetRequiredService<DrivelutionOptions>(),
                    sp.GetService<INetworkDownloader>());
            });
        }
        // macOS is no longer supported: nothing is registered on other platforms.

        return services;
    }

    private static void BridgeTracerToLogger(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetService<ILoggerFactory>();
        if (loggerFactory is not null)
        {
            GeneralTracer.SetExternalLogger(loggerFactory.CreateLogger("GeneralUpdate.Drivelution"));
        }
    }
}
