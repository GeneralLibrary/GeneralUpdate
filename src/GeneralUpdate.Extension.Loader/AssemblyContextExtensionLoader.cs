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
    // One load or unload of an extension at a time: two concurrent activations must not both
    // create a load context and drop one of them out of the record.
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private bool _disposed;

    /// <inheritdoc/>
    public async Task<LoadedExtension> LoadAsync(ExtensionMetadata metadata, string extensionDirectory, CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AssemblyContextExtensionLoader));
        if (metadata == null) throw new ArgumentNullException(nameof(metadata));

        var extensionId = metadata.Id;

        // Reuse the existing load context when the extension is already loaded.
        if (_loaded.TryGetValue(extensionId, out var existing))
        {
            return existing.Loaded;
        }

        // `LoadFromAssemblyPath` needs an absolute path; a relative `ExtensionsDirectory`
        // (e.g. the documented "./extensions") would throw here.
        extensionDirectory = Path.GetFullPath(extensionDirectory);

        var mainAssemblyPath = FindMainAssembly(extensionDirectory, metadata.Name);
        if (mainAssemblyPath == null)
        {
            throw new FileNotFoundException(
                $"No loadable assembly found for extension '{extensionId}' in '{extensionDirectory}'. " +
                "Expected '{name}.dll' or a single .dll file in the extension directory.");
        }

        await _loadGate.WaitAsync(cancellationToken);
        try
        {
            if (_loaded.TryGetValue(extensionId, out existing))
            {
                return existing.Loaded;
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
            return loaded;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task UnloadAsync(string extensionId, CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AssemblyContextExtensionLoader));

        await _loadGate.WaitAsync(cancellationToken);
        try
        {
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
        }
        finally
        {
            _loadGate.Release();
        }

        await Task.CompletedTask;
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
        Type? entryType;
        try
        {
            entryType = assembly.GetTypes()
                .FirstOrDefault(t =>
                    !t.IsAbstract &&
                    typeof(IExtensionEntryPoint).IsAssignableFrom(t));
        }
        catch (Exception ex)
        {
            // Types cannot be reflected over (a missing dependency, a type-load error): the
            // extension never started, and reporting a load would lie to the host.
            GeneralTracer.Error($"AssemblyContextExtensionLoader: the types of '{extensionId}' cannot be loaded. {ex.Message}");
            throw new InvalidOperationException(
                $"Failed to inspect the types of extension '{extensionId}' (a dependency may be missing).", ex);
        }

        if (entryType == null)
        {
            GeneralTracer.Info($"AssemblyContextExtensionLoader: no IExtensionEntryPoint found in '{extensionId}'; loading without an entry instance.");
            return null;
        }

        try
        {
            return (IExtensionEntryPoint?)Activator.CreateInstance(entryType);
        }
        catch (Exception ex)
        {
            // A throwing entry-point constructor is a failed load, not a load without a
            // feature entry point: the cached record would block every later attempt.
            GeneralTracer.Error($"AssemblyContextExtensionLoader: the entry point of '{extensionId}' threw during construction. {ex.Message}");
            throw new InvalidOperationException(
                $"The entry point of extension '{extensionId}' threw during construction.", ex);
        }
    }

    /// <summary>
    /// Isolated load context: extension-local dependencies resolve from the extension directory,
    /// everything else falls back to the default context (host assemblies).
    /// </summary>
    private sealed class ExtensionLoadContext : AssemblyLoadContext
    {
        /// <summary>
        /// Simple name of the host's contract assembly: the type an extension's entry point must
        /// implement comes from it, so it is never loaded twice under two identities.
        /// </summary>
        public static readonly string ContractAssemblyName =
            typeof(IExtensionEntryPoint).Assembly.GetName().Name!;

        private readonly AssemblyDependencyResolver _resolver;        private readonly string _extensionDirectory;

        public ExtensionLoadContext(string extensionId, string mainAssemblyPath)
            : base($"GeneralUpdate.Extension:{extensionId}", isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(mainAssemblyPath);
            _extensionDirectory = Path.GetDirectoryName(mainAssemblyPath) ?? string.Empty;
        }

        /// <summary>
        /// The default context's contract assembly. Loaded once and kept by name identity: a
        /// collectible context that pins a static slot must not collect the shared assembly,
        /// and every context must answer "is this the host's IExtensionEntryPoint" alike.
        /// </summary>
        private static readonly Lazy<Assembly> ContractAssembly = new(
            () => Default.LoadFromAssemblyName(new AssemblyName(ContractAssemblyName)));

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // 0. The host's contract assembly is shared before anything extension-local is
            //    consulted: an extension that ships its own GeneralUpdate.Extension.dll must
            //    still see the host's IExtensionEntryPoint, or its entry type would not be
            //    assignable to the host's interface and activation would silently do nothing.
            if (assemblyName.Name == ContractAssemblyName)
            {
                return ContractAssembly.Value;
            }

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

        _loadGate.Dispose();
        _disposed = true;
    }
}
