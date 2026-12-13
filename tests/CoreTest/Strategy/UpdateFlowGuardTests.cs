using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Download;
using GeneralUpdate.Core.Download.Abstractions;
using GeneralUpdate.Core.Download.Models;
using GeneralUpdate.Core.Event;
using GeneralUpdate.Core.Pipeline;
using GeneralUpdate.Core.Strategy;
using Moq;

namespace CoreTest.Strategy;

[Collection("NonParallel_EventManager")]
public class UpdateFlowGuardTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"GU_FlowGuards_{Guid.NewGuid():N}");
    private readonly System.Collections.Concurrent.ConcurrentQueue<UpdateInfoEventArgs> _updateInfos = new();

    public UpdateFlowGuardTests()
    {
        Directory.CreateDirectory(_directory);
        EventManager.Instance.AddListener<UpdateInfoEventArgs>((_, args) => _updateInfos.Enqueue(args));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task ClientStrategy_UnparseableLocalVersion_DoesNotStageEmptyUpdateOrLaunch()
    {
        // HasUpdate errs toward "update" for an unparseable local version, but the plan
        // builder cannot select any candidate. The strategy must stop with a 404 event
        // instead of sending an empty IPC contract and launching the upgrade process.
        var asset = new DownloadAsset("update.zip", "https://example.com/update.zip",
            100, null, "2.0.0", AppType: (int)AppType.Client);
        var source = new Mock<IDownloadSource>();
        source.Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DownloadSourceResult { Assets = new[] { asset }, HasMainUpdate = true });

        var strategy = new ClientStrategy { DownloadSource = source.Object };
        strategy.SetOsStrategy(Mock.Of<IStrategy>());
        var context = new UpdateContext
        {
            UpdateUrl = "https://example.com/update",
            ClientVersion = "not-a-version",
            MainAppName = "MainApp",
            InstallPath = _directory,
            BackupEnabled = false,
            VerifyChecksum = false,
            TempPath = _directory
        };
        strategy.Create(context);

        await strategy.ExecuteAsync();

        Assert.False(strategy.HasPreparedClientUpdate);
        var args = Assert.Single(_updateInfos);
        Assert.Equal(404, args.Info!.Code);
    }

    [Fact]
    public void Builder_OnlyUrlAndSecret_FillsSensibleIdentityDefaults()
    {
        var request = new UpdateRequestBuilder()
            .SetUpdateUrl("https://example.com/update")
            .SetAppSecretKey("secret-key")
            .Build();

        Assert.Equal("Client", request.MainAppName);
        Assert.Equal("1.0.0", request.ClientVersion);
        Assert.False(string.IsNullOrWhiteSpace(request.InstallPath));
        Assert.Equal("Update.exe", request.UpdateAppName);
    }

    [Fact]
    public async Task HashMiddleware_EmptyHash_ExistingFile_Passes()
    {
        var archive = Path.Combine(_directory, "pkg.zip");
        await File.WriteAllTextAsync(archive, "whatever");
        var middleware = new HashMiddleware();
        var context = new PipelineContext();
        context.Add("ZipFilePath", archive);
        context.Add("Hash", (string?)null);

        await middleware.InvokeAsync(context); // must not throw
    }

    [Fact]
    public async Task HashMiddleware_EmptyHash_MissingFile_Throws()
    {
        var middleware = new HashMiddleware();
        var context = new PipelineContext();
        context.Add("ZipFilePath", Path.Combine(_directory, "absent.zip"));
        context.Add("Hash", "");

        await Assert.ThrowsAsync<FileNotFoundException>(() => middleware.InvokeAsync(context));
    }
}
