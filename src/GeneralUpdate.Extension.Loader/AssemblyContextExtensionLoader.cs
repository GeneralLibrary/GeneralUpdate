using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Extension;
using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Core;

namespace GeneralUpdate.Extension.Loader;

/// <summary>
/// <see cref="IExtensionLoader"/> implementation backed by a collectible
/// <see cref="AssemblyLoadContext"/> per extension (net8.0+).
/// </summary>
/// <remarks>
/// AssemblyLoadContext is unavailable on netstandard2.0, which is why this loader lives in its
/// own package. Each extension is loaded into an isolated, unloadable context; extension-local
/// assemblies resolve from the extension directory and everything else falls back to the host
/// (default context), so host frameworks (e.g. GeneralUpdate.Extension itself) are shared.
/// </remarks>
public class AssemblyContextExtensionLoader : IExtensionLoader, IDisposable
{
    private sealed record LoadedRecord(
        ExtensionLoadContext LoadContext,
        LoadedExtension Loaded,
        WeakReference LoadContextReference);

    private readonly ConcurrentDictionary<string, LoadedRecord> _loaded =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <inheritdoc/>
    public Task<LoadedExtension> LoadAsync(ExtensionMetadata metadata, string extensionDirectory, CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AssemblyContextExtensionLoader));
        if (metadata == null) throw new ArgumentNullException(nameof(metadata));

        var extensionId = metadata.Id;

        // Reuse the existing load context when the extension is already loaded.
        if (_loaded.TryGetValue(extensionId, out var existing))
        {
            return Task.FromResult(existing.Loaded);
        }

        var mainAssemblyPath = FindMainAssembly(extensionDirectory, metadata.Name);
        if (mainAssemblyPath == null)
        {
            throw new FileNotFoundException(
                $"No loadable assembly found for extension '{extensionId}' in '{extensionDirectory}'. " +
                "Expected '{name}.dll' or a single .dll file in the extension directory.");
        }

        GeneralTracer.Info($"AssemblyContextExtensionLoader: loading '{extensionId}' from '{mainAssemblyPath}' into an isolated AssemblyLoadContext.");

        var loadContext = new ExtensionLoadContext(extensionId, mainAssemblyPath);
        LoadedExtension loaded;
        try
        {
            var assembly = loadContext.LoadFromAssemblyPath(mainAssemblyPath);
            var entryPoint = CreateEntryPoint(loadContext, assembly, extensionId);

            loaded = new LoadedExtension
            {
                ExtensionId = extensionId,
                Version = metadata.Version,
                Directory = extensionDirectory,
                EntryPoint = entryPoint,
                Assembly = assembly
            };
        }
        catch
        {
            loadContext.Unload();
            throw;
        }

        _loaded[extensionId] = new LoadedRecord(loadContext, loaded, new WeakReference(loadContext));
        return Task.FromResult(loaded);
    }

    /// <inheritdoc/>
    public Task UnloadAsync(string extensionId, CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AssemblyContextExtensionLoader));

        if (_loaded.TryRemove(extensionId, out var record))
        {
            GeneralTracer.Info($"AssemblyContextExtensionLoader: unloading '{extensionId}'.");
            var loadContext = record.LoadContext;
            var contextRef = record.LoadContextReference;
            record = null!; // release the strong reference BEFORE GC passes

            loadContext.Unload();
            WaitForUnload(contextRef);
        }
        else
        {
            GeneralTracer.Warn($"AssemblyContextExtensionLoader: unload requested for an extension that is not loaded. ExtensionId={extensionId}");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Best-effort GC passes so the collectible context is actually released. Takes only the
    /// WeakReference — a strong reference held anywhere on this call's stack (including this
    /// frame) would keep the context alive and defeat the collection loop.
    /// </summary>
    private static void WaitForUnload(WeakReference contextRef)
    {
        for (var i = 0; i < 5 && contextRef.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        if (contextRef.IsAlive)
        {
            GeneralTracer.Warn("AssemblyContextExtensionLoader: the load context may still be rooted; assembly unload deferred until references are released.");
        }
    }

    /// <inheritdoc/>
    public LoadedExtension? GetLoaded(string extensionId)
    {
        return _loaded.TryGetValue(extensionId, out var record) ? record.Loaded : null;
    }

    /// <summary>
    /// Returns a weak reference to the load context of a loaded extension, for tests/hosts that
    /// want to verify actual assembly unload behavior.
    /// </summary>
    public WeakReference? GetLoadContextReference(string extensionId)
    {
        return _loaded.TryGetValue(extensionId, out var record) ? record.LoadContextReference : null;
    }

    private static string? FindMainAssembly(string extensionDirectory, string? extensionName)
    {
        // Convention 1: {extensionName}.dll
        if (!string.IsNullOrWhiteSpace(extensionName))
        {
            var candidate = Path.Combine(extensionDirectory, extensionName + ".dll");
            if (File.Exists(candidate)) return candidate;
        }

        // Convention 2: the only .dll in the directory
        var dlls = Directory.GetFiles(extensionDirectory, "*.dll");
        if (dlls.Length == 1) return dlls[0];

        // Convention 3: a .dll whose name matches the directory name
        var dirName = new DirectoryInfo(extensionDirectory).Name;
        var byDir = Path.Combine(extensionDirectory, dirName + ".dll");
        if (File.Exists(byDir)) return byDir;

        return null;
    }

    private static IExtensionEntryPoint? CreateEntryPoint(ExtensionLoadContext loadContext, Assembly assembly, string extensionId)
    {
        try
        {
            var entryType = assembly.GetTypes()
                .FirstOrDefault(t =>
                    !t.IsAbstract &&
                    typeof(IExtensionEntryPoint).IsAssignableFrom(t));

            if (entryType == null)
            {
                GeneralTracer.Info($"AssemblyContextExtensionLoader: no IExtensionEntryPoint found in '{extensionId}'; loading without an entry instance.");
                return null;
            }

            var instance = Activator.CreateInstance(entryType);
            return instance as IExtensionEntryPoint;
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"AssemblyContextExtensionLoader: failed to create the entry point for '{extensionId}'. {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Isolated load context: extension-local dependencies resolve from the extension directory,
    /// everything else falls back to the default context (host assemblies).
    /// </summary>
    private sealed class ExtensionLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;
        private readonly string _extensionDirectory;

        public ExtensionLoadContext(string extensionId, string mainAssemblyPath)
            : base($"GeneralUpdate.Extension:{extensionId}", isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(mainAssemblyPath);
            _extensionDirectory = Path.GetDirectoryName(mainAssemblyPath) ?? string.Empty;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // 1. deps.json-based resolution (packages shipped with the extension)
            var resolvedPath = _resolver.ResolveAssemblyToPath(assemblyName);
            if (resolvedPath != null)
            {
                return LoadFromAssemblyPath(resolvedPath);
            }

            // 2. loose assemblies sitting next to the main extension assembly
            var localPath = Path.Combine(_extensionDirectory, assemblyName.Name + ".dll");
            if (File.Exists(localPath))
            {
                return LoadFromAssemblyPath(localPath);
            }

            // 3. fall back to the default context — host assemblies are shared, which is also
            //    what makes unloading possible (shared framework assemblies are never collected).
            return null;
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            var resolvedPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (resolvedPath != null)
            {
                return LoadUnmanagedDllFromPath(resolvedPath);
            }
            return nint.Zero;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;

        foreach (var extensionId in _loaded.Keys.ToList())
        {
            if (_loaded.TryRemove(extensionId, out var record))
            {
                var loadContext = record.LoadContext;
                var contextRef = record.LoadContextReference;
                record = null!;
                loadContext.Unload();
                WaitForUnload(contextRef);
            }
        }

        _disposed = true;
    }
}
