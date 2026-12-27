using System.Text.Json;

namespace CoreTest.Shared;

/// <summary>
///     Deploys the probe's runnable runtime into a test installation tree so the E2E suite
///     can exercise real process launches: the apphost copied under the app/updater names
///     plus every runtime assembly listed in StartupHealthProbe.deps.json. The apphost
///     embeds a relative reference to StartupHealthProbe.dll, so the entry assembly and its
///     config files travel with the exe under their original names.
/// </summary>
public static class UpdaterDeployment
{
    /// <summary>
    ///     The apphost executable produced next to the probe assembly. Windows apphosts
    ///     carry the .exe suffix; Linux/macOS apphosts are extensionless.
    /// </summary>
    public static string AppHostName =>
        OperatingSystem.IsWindows() ? "StartupHealthProbe.exe" : "StartupHealthProbe";

    public const string EntryAssemblyName = "StartupHealthProbe.dll";

    /// <summary>
    ///     Copies the probe runtime into <paramref name="targetDirectory"/> and returns the
    ///     full path of the deployed entry executable (<paramref name="entryExeName"/>).
    /// </summary>
    public static string Deploy(string targetDirectory, string entryExeName)
    {
        var baseDirectory = AppContext.BaseDirectory;
        Directory.CreateDirectory(targetDirectory);

        foreach (var relative in CollectRuntimeFiles(baseDirectory))
        {
            // deps.json lists assets under their pack layout ("lib/net8.0/X.dll") while the
            // test output directory is flat — resolve both shapes before giving up.
            var source = Path.Combine(baseDirectory, relative);
            if (!File.Exists(source))
                source = Path.Combine(baseDirectory, Path.GetFileName(relative));
            if (!File.Exists(source)) continue;
            File.Copy(source, Path.Combine(targetDirectory, Path.GetFileName(relative)), overwrite: true);
        }

        var entryTarget = Path.Combine(targetDirectory, entryExeName);
        File.Copy(Path.Combine(baseDirectory, AppHostName), entryTarget, overwrite: true);
        return entryTarget;
    }

    /// <summary>
    ///     Reads StartupHealthProbe.deps.json and flattens every runtime file it lists
    ///     (the probe entry assembly, GeneralUpdate.* assemblies and their NuGet runtime
    ///     dependencies such as Microsoft.Data.Sqlite and SQLitePCLRaw).
    /// </summary>
    private static List<string> CollectRuntimeFiles(string baseDirectory)
    {
        var files = new List<string> { EntryAssemblyName, "StartupHealthProbe.deps.json", "StartupHealthProbe.runtimeconfig.json" };
        var depsPath = Path.Combine(baseDirectory, "StartupHealthProbe.deps.json");
        if (!File.Exists(depsPath)) return files;

        using var document = JsonDocument.Parse(File.ReadAllText(depsPath));
        if (!document.RootElement.TryGetProperty("targets", out var targets)) return files;

        foreach (var target in targets.EnumerateObject())
        foreach (var library in target.Value.EnumerateObject())
        {
            if (!library.Value.TryGetProperty("runtime", out var runtime)) continue;
            foreach (var asset in runtime.EnumerateObject())
            {
                var relative = asset.Name.Replace('/', Path.DirectorySeparatorChar);
                if (!files.Contains(relative)) files.Add(relative);
            }
        }

        return files;
    }
}
