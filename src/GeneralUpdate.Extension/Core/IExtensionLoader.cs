using System;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Extension.Common.Models;

namespace GeneralUpdate.Extension.Core;

/// <summary>
/// Optional entry-point contract that an extension assembly may implement.
/// When the host uses an <see cref="IExtensionLoader"/> (e.g. the AssemblyLoadContext-based
/// GeneralUpdate.Extension.Loader sample under samples/), the loader looks up the first type implementing
/// this interface in the extension's main assembly and instantiates it.
/// </summary>
public interface IExtensionEntryPoint
{
    /// <summary>Called when the extension is activated (loaded).</summary>
    /// <param name="services">Optional host service provider for service discovery.</param>
    Task OnActivateAsync(IServiceProvider? services = null);

    /// <summary>Called when the extension is deactivated (about to be unloaded).</summary>
    Task OnDeactivateAsync();
}

/// <summary>
/// Represents a successfully loaded extension instance.
/// </summary>
public class LoadedExtension
{
    /// <summary>Extension ID.</summary>
    public string ExtensionId { get; set; } = string.Empty;

    /// <summary>Extension version that was loaded.</summary>
    public string? Version { get; set; }

    /// <summary>Directory the extension was loaded from.</summary>
    public string? Directory { get; set; }

    /// <summary>The entry instance when the extension implements <see cref="IExtensionEntryPoint"/>; otherwise null.</summary>
    public IExtensionEntryPoint? EntryPoint { get; set; }

    /// <summary>The main assembly (set by concrete loaders; typed as object to stay framework-agnostic on netstandard2.0).</summary>
    public object? Assembly { get; set; }
}

/// <summary>
/// Loads/unloads installed extensions. Host-specific; the default implementation in
/// <see cref="GeneralUpdate.Extension"/> is a registry-only loader (no assembly isolation).
/// Use the GeneralUpdate.Extension.Loader sample project (net8.0, under samples/) for collectible
/// AssemblyLoadContext-based loading with real unload support.
/// </summary>
public interface IExtensionLoader
{
    /// <summary>
    /// Loads the extension's main assembly from its install directory and instantiates its entry point.
    /// </summary>
    Task<LoadedExtension> LoadAsync(ExtensionMetadata metadata, string extensionDirectory, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unloads a previously loaded extension. Implementations supporting assembly isolation
    /// should release their load context here.
    /// </summary>
    Task UnloadAsync(string extensionId, CancellationToken cancellationToken = default);

    /// <summary>Returns the loaded extension for the given ID, or null when not loaded.</summary>
    LoadedExtension? GetLoaded(string extensionId);
}
