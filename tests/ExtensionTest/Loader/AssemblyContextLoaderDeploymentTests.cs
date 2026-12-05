using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Loader;

namespace ExtensionTest.Loader;

/// <summary>
/// The loader against the deployment layouts that break the naive ones: a relative extension
/// directory (the documented "./extensions" configuration), and an extension that ships its own
/// copy of the host's contract assembly.
/// </summary>
public class AssemblyContextLoaderDeploymentTests : IDisposable
{
    private readonly string _workingDir;
    private readonly AssemblyContextExtensionLoader _loader = new();

    public AssemblyContextLoaderDeploymentTests()
    {
        _workingDir = Path.Combine(Path.GetTempPath(), $"ExtLoaderDeploy_{Guid.NewGuid()}");
        Directory.CreateDirectory(_workingDir);
    }

    public void Dispose()
    {
        _loader.Dispose();
        try
        {
            if (Directory.Exists(_workingDir)) Directory.Delete(_workingDir, true);
        }
        catch
        {
            // The directory may be locked briefly until the collectible context is finalized.
        }
    }

    private static void StageSampleExtension(string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "TestExtensionSample.dll"),
            Path.Combine(targetDir, "TestExtensionSample.dll"), true);
    }

    private static ExtensionMetadata Metadata(string id = "deploy-id") => new()
    {
        Id = id,
        Name = "TestExtensionSample",
        Version = "1.0.0"
    };

    [Fact]
    public async Task Load_相对扩展目录_激活成功()
    {
        // `LoadFromAssemblyPath` requires an absolute path, so the documented "./extensions"
        // configuration used to throw instead of activating the extension. When the working
        // directory and the temp directory sit on different drives (CI), no relative spelling
        // exists and the test steps aside.
        var relativeDir = Path.GetRelativePath(Environment.CurrentDirectory, _workingDir);
        if (Path.IsPathRooted(relativeDir))
        {
            return;
        }
        StageSampleExtension(_workingDir);

        var loaded = await _loader.LoadAsync(Metadata(), "./" + relativeDir);

        Assert.NotNull(loaded.EntryPoint);
        Assert.Equal(Path.GetFullPath(_workingDir), Path.GetFullPath(loaded.Directory!));
        Assert.NotNull(_loader.GetLoaded("deploy-id"));
    }

    [Fact]
    public async Task Load_扩展自带契约程序集副本_入口点仍被识别()
    {
        // A normally built extension ships its own GeneralUpdate.Extension.dll. Resolving that
        // copy into the collectible context used to create a second IExtensionEntryPoint type,
        // so no entry point was found and activation silently did nothing.
        var extensionDir = Path.Combine(_workingDir, "TestExtensionSample");
        StageSampleExtension(extensionDir);
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "GeneralUpdate.Extension.dll"),
            Path.Combine(extensionDir, "GeneralUpdate.Extension.dll"), true);

        var loaded = await _loader.LoadAsync(Metadata("vendor-contract-id"), extensionDir);

        Assert.NotNull(loaded.EntryPoint);
        await loaded.EntryPoint!.OnActivateAsync(); // the entry point implements the HOST's interface
        Assert.NotNull(_loader.GetLoaded("vendor-contract-id"));

        // The contract assembly of the load context is the host's, not the shipped copy.
        var entryType = ((System.Reflection.Assembly)loaded.Assembly!).GetTypes()
            .Single(t => t.Name == "TestEntryPoint");
        var contextAssembly = entryType.GetInterfaces()
            .Single(i => i.Name == "IExtensionEntryPoint");
        Assert.Same(typeof(GeneralUpdate.Extension.Core.IExtensionEntryPoint).Assembly, contextAssembly.Assembly);
    }

    [Fact]
    public async Task LoadAsync_入口点构造抛出_加载失败且记录不残留()
    {
        // A throwing entry-point constructor is a failed load: reporting a load without an
        // entry point used to make the host announce a successful activation, and the cached
        // record blocked every later attempt.
        var extensionDir = Path.Combine(_workingDir, "ThrowingExtension");
        Directory.CreateDirectory(extensionDir);
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "TestExtensionSample.dll"),
            Path.Combine(extensionDir, "TestExtensionSample.dll"), true);

        Environment.SetEnvironmentVariable("TESTEXTENSIONSAMPLE_THROW_IN_CTOR", "1");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => _loader.LoadAsync(Metadata("throwing-id"), extensionDir));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TESTEXTENSIONSAMPLE_THROW_IN_CTOR", null);
        }

        Assert.Null(_loader.GetLoaded("throwing-id"));

        // No stale record: the extension now loads normally on the next attempt.
        var recovered = await _loader.LoadAsync(Metadata("throwing-id"), extensionDir);
        Assert.NotNull(recovered.EntryPoint);
    }

    [Fact]
    public async Task 并发加载同一扩展_只产生一个加载上下文()
    {
        // Two concurrent activations must not both build a context and drop one out of the
        // record — that losing context would never be unloaded.
        var extensionDir = Path.Combine(_workingDir, "TestExtensionSample");
        StageSampleExtension(extensionDir);

        var loads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            _loader.LoadAsync(Metadata("concurrent-id"), extensionDir)));

        Assert.All(loads, loaded => Assert.Equal("concurrent-id", loaded.ExtensionId));
        var context = _loader.GetLoadContextReference("concurrent-id");
        Assert.NotNull(context);

        // Unload once — a lost duplicate context would have left the record unable to unload
        // everything it created.
        await _loader.UnloadAsync("concurrent-id");
        Assert.Null(_loader.GetLoaded("concurrent-id"));
    }
}
