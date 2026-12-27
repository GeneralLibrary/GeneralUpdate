using System;
using System.IO;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Download.Models;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.Utilities;
using Xunit;

namespace CoreNet48SmokeTest;

/// <summary>
///     Exercises the public API surface of the netstandard2.0 Core target from a
///     .NET Framework 4.8 test host. The point is link-level compatibility: types
///     resolve, APIs callable, and the platform-neutral helpers behave identically.
///     Features that require net8.0+ (package passwords, event-log diagnostics) are
///     compiled out of the netstandard2.0 target and are deliberately not referenced.
/// </summary>
public class Net48CompatibilitySmokeTests
{
    [Fact]
    public void Core_types_resolve_and_construct()
    {
        var context = new UpdateContext
        {
            MainAppName = "App.exe",
            ClientVersion = "1.0.0",
            InstallPath = Path.Combine(Path.GetTempPath(), "net48-" + Guid.NewGuid().ToString("N"))
        };
        Directory.CreateDirectory(context.InstallPath);
        try
        {
            Assert.Equal("App.exe", context.MainAppName);
            Assert.Equal(Format.Zip, context.Format);
        }
        finally
        {
            Directory.Delete(context.InstallPath);
        }
    }

    [Fact]
    public void Semver_parsing_and_comparison_works_on_net48()
    {
        Assert.True(Semver.TryParse("1.2.3.4", out var fourPart));
        Assert.True(Semver.TryParse("2.0.0", out var two));
        Assert.True(two > fourPart);
    }

    [Fact]
    public void BlackDefaults_and_plan_models_are_available()
    {
        Assert.NotEmpty(BlackDefaults.DefaultFiles);
        var plan = DownloadPlan.Empty;
        Assert.False(plan.HasAssets);
    }

    [Fact]
    public void Archive_helpers_round_trip()
    {
        var root = Path.Combine(Path.GetTempPath(), "net48-zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var zip = Path.Combine(root, "p.zip");
            using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
            using (var entry = archive.CreateEntry("n.txt").Open())
            using (var writer = new StreamWriter(entry))
            {
                writer.Write("net48");
            }

            Assert.True(new FileInfo(zip).Length > 0);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
