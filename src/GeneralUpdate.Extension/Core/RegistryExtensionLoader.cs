using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Extension.Common.Models;

namespace GeneralUpdate.Extension.Core;

/// <summary>
/// Default registry-only loader used when no <see cref="IExtensionLoader"/> is configured.
/// It does not touch assemblies: activation simply registers the extension as loaded so that
/// activate/deactivate bookkeeping works on every target framework.
/// </summary>
public class RegistryExtensionLoader : IExtensionLoader
{
    private readonly ConcurrentDictionary<string, LoadedExtension> _loaded = new();

    /// <inheritdoc/>
    public Task<LoadedExtension> LoadAsync(ExtensionMetadata metadata, string extensionDirectory, CancellationToken cancellationToken = default)
    {
        var loaded = new LoadedExtension
        {
            ExtensionId = metadata.Id,
            Version = metadata.Version,
            Directory = extensionDirectory
        };

        _loaded[metadata.Id] = loaded;
        return Task.FromResult(loaded);
    }

    /// <inheritdoc/>
    public Task UnloadAsync(string extensionId, CancellationToken cancellationToken = default)
    {
        _loaded.TryRemove(extensionId, out _);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public LoadedExtension? GetLoaded(string extensionId)
    {
        return _loaded.TryGetValue(extensionId, out var loaded) ? loaded : null;
    }
}
