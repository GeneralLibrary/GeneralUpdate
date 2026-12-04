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
