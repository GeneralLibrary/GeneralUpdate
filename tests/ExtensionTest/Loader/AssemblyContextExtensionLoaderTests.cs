using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Loader;

namespace ExtensionTest;

/// <summary>
/// Tests for the collectible AssemblyLoadContext-based loader (GeneralUpdate.Extension.Loader).
/// </summary>
public class AssemblyContextExtensionLoaderTests : IDisposable
{
    private readonly string _extensionDir;
    private readonly AssemblyContextExtensionLoader _loader;

    public AssemblyContextExtensionLoaderTests()
    {
        _extensionDir = Path.Combine(Path.GetTempPath(), $"ExtLoaderTest_{Guid.NewGuid()}");
        Directory.CreateDirectory(_extensionDir);
        _loader = new AssemblyContextExtensionLoader();

        // Stage the sample extension assembly into an isolated directory.
        // Its reference to GeneralUpdate.Extension resolves via the default context.
        var sampleAssemblyPath = Path.Combine(AppContext.BaseDirectory, "TestExtensionSample.dll");
        File.Copy(sampleAssemblyPath, Path.Combine(_extensionDir, "TestExtensionSample.dll"), true);
    }

    public void Dispose()
    {
        _loader.Dispose();
        try
        {
            if (Directory.Exists(_extensionDir)) Directory.Delete(_extensionDir, true);
        }
        catch
        {
            // The directory may be locked briefly until the collectible context is finalized.
        }
    }

    private static ExtensionMetadata Metadata(string name = "TestExtensionSample") => new()
    {
        Id = "loader-test-id",
        Name = name,
        Version = "1.0.0"
    };

    [Fact]
    public async Task Load_按约定发现主程序集并实例化入口点()
    {
        var loaded = await _loader.LoadAsync(Metadata(), _extensionDir);

        Assert.Equal("loader-test-id", loaded.ExtensionId);
        Assert.Equal("1.0.0", loaded.Version);
        Assert.NotNull(loaded.EntryPoint);
        Assert.NotNull(loaded.Assembly);

        // OnActivateAsync on the isolated entry instance must run without error.
        await loaded.EntryPoint!.OnActivateAsync();

        Assert.NotNull(_loader.GetLoaded("loader-test-id"));
    }

    [Fact]
    public async Task Load_重复加载_复用同一实例()
    {
        var first = await _loader.LoadAsync(Metadata(), _extensionDir);
        var second = await _loader.LoadAsync(Metadata(), _extensionDir);

        Assert.Same(first, second);
    }

    [Fact]
    public async Task Load_无程序集_抛出FileNotFound()
    {
        var emptyDir = Path.Combine(_extensionDir, "empty");
        Directory.CreateDirectory(emptyDir);

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => _loader.LoadAsync(Metadata(name: "missing"), emptyDir));
    }

    [Fact]
    public async Task Unload_释放后加载上下文可被回收()
    {
        // Load through a helper: a LoadedExtension (and its Assembly — which roots the load
        // context) must not linger in a Debug-JIT'd local slot of this test method.
        LoadOnly(_loader, _extensionDir, "TestExtensionSample");

        var contextRef = _loader.GetLoadContextReference("loader-test-id");
        Assert.NotNull(contextRef);
        Assert.True(contextRef!.IsAlive);

        await _loader.UnloadAsync("loader-test-id");

        Assert.Null(_loader.GetLoaded("loader-test-id"));

        // Collectible ALC should become collectible once unrooted. Poll instead of a fixed
        // handful of GC passes: a CI runner's concurrent/server GC may need more cycles and
        // a little wall-clock time to actually free the context. A real leak (a live root)
        // never collects, so the polling budget does not weaken the assertion.
        for (var i = 0; i < 20 && contextRef.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(10);
        }

        Assert.False(contextRef.IsAlive, "the AssemblyLoadContext should have been collected after unload");
    }

    private static void LoadOnly(AssemblyContextExtensionLoader loader, string dir, string name)
    {
        loader.LoadAsync(Metadata(name), dir).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Unload_未加载的扩展_不抛出()
    {
        await _loader.UnloadAsync("never-loaded");
        Assert.Null(_loader.GetLoaded("never-loaded"));
    }

    [Fact]
    public async Task Host激活管线_通过加载器拉起扩展()
    {
        // Wire the loader into the host: Activate uses loader.LoadAsync + entry point.
        var extensionsDir = Path.Combine(Path.GetTempPath(), $"ExtLoaderHost_{Guid.NewGuid()}");
        Directory.CreateDirectory(extensionsDir);
        try
        {
            var catalog = new GeneralUpdate.Extension.Catalog.ExtensionCatalog(extensionsDir);
            catalog.AddOrUpdateInstalledExtension(new ExtensionMetadata
            {
                Id = "host-loaded-id",
                Name = "TestExtensionSample",
                Version = "1.0.0"
            });
            File.Copy(
                Path.Combine(_extensionDir, "TestExtensionSample.dll"),
                Path.Combine(extensionsDir, "TestExtensionSample", "TestExtensionSample.dll"),
                true);

            using var host = new GeneralUpdate.Extension.Core.GeneralExtensionHost(
                new GeneralUpdate.Extension.Common.Models.ExtensionHostOptions
                {
                    HostVersion = "1.0.0",
                    ExtensionsDirectory = extensionsDir,
                    ServerUrl = "https://server.example"
                },
                new Moq.Mock<GeneralUpdate.Extension.Communication.IExtensionHttpClient>().Object,
                catalog,
                new GeneralUpdate.Extension.Compatibility.VersionCompatibilityChecker(),
                new GeneralUpdate.Extension.Download.DownloadQueueManager(),
                new GeneralUpdate.Extension.Dependencies.DependencyResolver(catalog),
                new GeneralUpdate.Extension.Compatibility.PlatformMatcher(),
                loader: _loader);

            await host.ActivateExtensionAsync("host-loaded-id");
            Assert.NotNull(_loader.GetLoaded("host-loaded-id"));

            await host.DeactivateExtensionAsync("host-loaded-id");
            Assert.Null(_loader.GetLoaded("host-loaded-id"));
        }
        finally
        {
            try { if (Directory.Exists(extensionsDir)) Directory.Delete(extensionsDir, true); } catch { }
        }
    }
}
