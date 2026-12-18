# GeneralUpdate.Extension.Loader

Collectible [AssemblyLoadContext](https://learn.microsoft.com/dotnet/standard/assembly/unloadability)-based loader for [GeneralUpdate.Extension](https://www.nuget.org/packages/GeneralUpdate.Extension).

`AssemblyLoadContext` is not available on `netstandard2.0`, so this loader cannot live in the
main package and is provided as a separate `net8.0` sample project instead. Copy
`AssemblyContextExtensionLoader.cs` into the host (or reference this project) and plug it into
the host builder:

```csharp
var host = new ExtensionHostBuilder()
    .WithOptions(o => { o.HostVersion = "1.0.0"; o.ExtensionsDirectory = "./extensions"; })
    .ConfigureServices(services =>
        services.AddSingleton<IExtensionLoader, AssemblyContextExtensionLoader>())
    .Build();

await host.ActivateExtensionAsync(extensionId); // loads the assembly in its own collectible ALC
await host.DeactivateExtensionAsync(extensionId); // unloads the ALC
```

Behavior:

- The main assembly is discovered by convention: `{extensionName}.dll` if present, otherwise the
  single `.dll` in the extension directory.
- Each extension gets its own collectible `AssemblyLoadContext`; dependencies are resolved from
  the extension directory first, then fall back to the default context (host assemblies are shared).
- The first non-abstract type implementing `IExtensionEntryPoint` is instantiated and its
  `OnActivateAsync`/`OnDeactivateAsync` are invoked by the host's activate/deactivate pipeline.
- `UnloadAsync` releases the load context and performs a best-effort GC pass so the assembly is
  actually unloaded (verify with the returned `WeakReference`).
