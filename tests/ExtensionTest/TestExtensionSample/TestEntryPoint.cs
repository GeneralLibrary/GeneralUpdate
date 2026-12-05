using System;
using System.Threading.Tasks;
using GeneralUpdate.Extension.Core;

namespace TestExtensionSample;

/// <summary>
/// Minimal entry point implementation used to verify isolated (AssemblyLoadContext) loading.
/// </summary>
public sealed class TestEntryPoint : IExtensionEntryPoint
{
    public static int ActivateCount { get; private set; }

    public TestEntryPoint()
    {
        // Deployment test hook: an entry-point constructor that throws must fail the load.
        if (Environment.GetEnvironmentVariable("TESTEXTENSIONSAMPLE_THROW_IN_CTOR") == "1")
        {
            throw new InvalidOperationException("simulated: this extension cannot start (missing license)");
        }
    }

    public Task OnActivateAsync(IServiceProvider? services = null)
    {
        ActivateCount++;
        return Task.CompletedTask;
    }

    public Task OnDeactivateAsync()
    {
        return Task.CompletedTask;
    }
}
