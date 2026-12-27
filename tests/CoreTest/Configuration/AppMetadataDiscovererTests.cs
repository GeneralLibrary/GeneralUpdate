using CoreTest.Shared;
using GeneralUpdate.Core.Configuration;

namespace CoreTest.Configuration;

/// <summary>
///     Manifest discovery must let the manifest win over hard-coded fallback defaults
///     (a stale ClientVersion would cause an endless update loop) while never overriding
///     explicit caller choices for the secondary identity fields.
/// </summary>
public class AppMetadataDiscovererTests : IDisposable
{
    private readonly InstallTree _tree = new("discover");

    [Fact]
    public void Full_manifest_fills_every_identity_field()
    {
        _tree.WriteManifest(
            mainAppName: "MyApp.exe",
            clientVersion: "3.1.4",
            appType: "Client",
            updateAppName: "MyUpdate.exe",
            upgradeClientVersion: "3.0.9",
            productId: "prod-42");

        var context = new UpdateContext { InstallPath = _tree.InstallPath };
        AppMetadataDiscoverer.Discover(context);

        Assert.Equal("MyApp.exe", context.MainAppName);
        Assert.Equal("3.1.4", context.ClientVersion);
        Assert.Equal("MyUpdate.exe", context.UpdateAppName);
        Assert.Equal("3.0.9", context.UpgradeClientVersion);
        Assert.Equal("prod-42", context.ProductId);
        Assert.Equal(AppType.Client, context.AppType);
    }

    [Fact]
    public void Manifest_overrides_fallback_defaults_for_primary_identity()
    {
        _tree.WriteManifest(mainAppName: "Real.exe", clientVersion: "7.0.0");

        var context = new UpdateContext
        {
            InstallPath = _tree.InstallPath
            // MainAppName/ClientVersion keep the class defaults ("Client"/"1.0.0")
        };
        AppMetadataDiscoverer.Discover(context);

        Assert.Equal("Real.exe", context.MainAppName);
        Assert.Equal("7.0.0", context.ClientVersion);
    }

    [Fact]
    public void Caller_values_win_for_secondary_fields()
    {
        _tree.WriteManifest(upgradeClientVersion: "1.0.0", productId: "from-manifest");

        var context = new UpdateContext
        {
            InstallPath = _tree.InstallPath,
            UpgradeClientVersion = "9.9.9",
            ProductId = "caller-chosen"
        };
        AppMetadataDiscoverer.Discover(context);

        Assert.Equal("9.9.9", context.UpgradeClientVersion);
        Assert.Equal("caller-chosen", context.ProductId);
    }

    [Fact]
    public void Empty_secondary_fields_are_filled_from_the_manifest()
    {
        _tree.WriteManifest(upgradeClientVersion: "2.2.2", productId: "pid-7");

        var context = new UpdateContext { InstallPath = _tree.InstallPath };
        AppMetadataDiscoverer.Discover(context);

        Assert.Equal("2.2.2", context.UpgradeClientVersion);
        Assert.Equal("pid-7", context.ProductId);
    }

    [Theory]
    [InlineData("OssClient", AppType.OssClient)]
    [InlineData("Upgrade", AppType.Upgrade)]
    [InlineData("bogus", null)]
    public void AppType_is_parsed_only_when_valid(string manifestValue, AppType? expected)
    {
        _tree.WriteManifest(appType: manifestValue);

        var context = new UpdateContext { InstallPath = _tree.InstallPath };
        AppMetadataDiscoverer.Discover(context);

        Assert.Equal(expected, context.AppType);
    }

    [Fact]
    public void Explicit_app_type_is_never_overwritten()
    {
        _tree.WriteManifest(appType: "OssClient");

        var context = new UpdateContext { InstallPath = _tree.InstallPath, AppType = AppType.Client };
        AppMetadataDiscoverer.Discover(context);

        Assert.Equal(AppType.Client, context.AppType);
    }

    [Fact]
    public void Missing_manifest_leaves_the_context_untouched()
    {
        var context = new UpdateContext { InstallPath = _tree.InstallPath, ClientVersion = "5.0.0" };
        AppMetadataDiscoverer.Discover(context);

        Assert.Equal("5.0.0", context.ClientVersion);
        Assert.Null(context.AppType);
    }

    [Fact]
    public void Corrupt_manifest_is_tolerated()
    {
        _tree.WriteRawManifest("{ this is not json");

        var context = new UpdateContext { InstallPath = _tree.InstallPath, ClientVersion = "5.0.0" };
        AppMetadataDiscoverer.Discover(context);

        Assert.Equal("5.0.0", context.ClientVersion);
        // No manifest field survived the failed parse, so the default name stays.
        Assert.Equal("Client", context.MainAppName);
    }

    [Fact]
    public void Null_install_path_falls_back_to_the_process_base_directory()
    {
        var context = new UpdateContext { InstallPath = null };
        AppMetadataDiscoverer.Discover(context);

        Assert.Equal(AppDomain.CurrentDomain.BaseDirectory, context.InstallPath);
    }

    [Fact]
    public void Null_context_throws()
    {
        Assert.Throws<ArgumentNullException>(() => AppMetadataDiscoverer.Discover(null!));
    }

    public void Dispose() => _tree.Dispose();
}
