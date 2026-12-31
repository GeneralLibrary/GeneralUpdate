using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Loader;

namespace ExtensionTest;

/// <summary>
///     The ALC-recycling assertion lives in its own class because the CI coverage run
///     excludes it by fully-qualified name: the XPlat Code Coverage data collector keeps
///     a collectible AssemblyLoadContext alive after unload (its instrumentation pins
///     assembly/context references), so the weak reference never clears there. The
///     functional behavior still runs in the plain Test (Windows) step, where the same
///     assertion passes reliably.
/// </summary>
public class AssemblyContextCollectibilityTests : IDisposable
{
    private readonly string _extensionDir;
    private readonly AssemblyContextExtensionLoader _loader;

    public AssemblyContextCollectibilityTests()
    {
        _extensionDir = Path.Combine(Path.GetTempPath(), $"ExtCollectTest_{Guid.NewGuid()}");
        Directory.CreateDirectory(_extensionDir);
        _loader = new AssemblyContextExtensionLoader();

        var sampleAssemblyPath = Path.Combine(AppContext.BaseDirectory, "TestExtensionSample.dll");
        File.Copy(sampleAssemblyPath, Path.Combine(_extensionDir, "TestExtensionSample.dll"), true);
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
        for (var i = 0; i < 50 && contextRef.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(20);
        }

        Assert.False(contextRef.IsAlive, "the AssemblyLoadContext should have been collected after unload");
    }

    private static ExtensionMetadata Metadata(string name = "TestExtensionSample") => new()
    {
        Id = "loader-test-id",
        Name = name,
        Version = "1.0.0"
    };

    private static void LoadOnly(AssemblyContextExtensionLoader loader, string dir, string name)
    {
        loader.LoadAsync(Metadata(name), dir).GetAwaiter().GetResult();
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
}
