using System.IO.Compression;
using GeneralUpdate.Extension.Catalog;
using GeneralUpdate.Extension.Concurrency;
using GeneralUpdate.Extension.Compatibility;
using GeneralUpdate.Extension.Common.DTOs;
using GeneralUpdate.Extension.Common.Enums;
using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Core;
using GeneralUpdate.Extension.Dependencies;
using GeneralUpdate.Extension.Download;
using GeneralUpdate.Extension.Utilities;
using Moq;
using Newtonsoft.Json;

namespace ExtensionTest;

/// <summary>
/// Production-hardening tests: server-controlled field sanitization, cross-process catalog
/// locking, download retries, and the manual/auto "check and apply updates" pipeline.
/// </summary>
public class ProductionHardeningTests : IDisposable
{
    private readonly string _extensionsDir;
    private readonly Mock<IExtensionHttpClient> _httpMock;

    public ProductionHardeningTests()
    {
        _extensionsDir = Path.Combine(Path.GetTempPath(), $"ExtHardening_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_extensionsDir);
        _httpMock = new Mock<IExtensionHttpClient>();
    }

    public void Dispose()
    {
        if (Directory.Exists(_extensionsDir)) Directory.Delete(_extensionsDir, true);
    }

    private GeneralExtensionHost CreateHost(Action<ExtensionHostOptions>? configure = null)
    {
        var options = new ExtensionHostOptions
        {
            HostVersion = "1.0.0",
            ServerUrl = "https://server.example",
            ExtensionsDirectory = _extensionsDir
        };
        configure?.Invoke(options);

        var catalog = new ExtensionCatalog(options.ExtensionsDirectory, options.SideBySideVersions);
        return new GeneralExtensionHost(
            options,
            _httpMock.Object,
            catalog,
            new VersionCompatibilityChecker(),
            new DownloadQueueManager(retryDelay: TimeSpan.FromMilliseconds(10)),
            new DependencyResolver(catalog),
            new PlatformMatcher());
    }

    private static HttpResponseDTO<PagedResultDTO<ExtensionDTO>> Page(params ExtensionDTO[] items)
    {
        return new HttpResponseDTO<PagedResultDTO<ExtensionDTO>>
        {
            Code = "",
            Body = new PagedResultDTO<ExtensionDTO> { Items = items, TotalCount = items.Length }
        };
    }

    private static ExtensionDTO ServerExtension(string id, string version, string? name = null, string? format = null)
    {
        return new ExtensionDTO
        {
            Id = id,
            Name = name ?? id,
            Version = version,
            Format = format ?? ".zip",
            SupportedPlatforms = TargetPlatform.All,
            Status = true
        };
    }

    private string CreateZip(string dir, string fileName, ExtensionMetadata? manifest = null)
    {
        Directory.CreateDirectory(dir);
        var zipPath = Path.Combine(dir, fileName);
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("payload.txt");
        using (var writer = new StreamWriter(entry.Open()))
            writer.Write("content");
        if (manifest != null)
        {
            var manifestEntry = archive.CreateEntry("manifest.json");
            using (var writer = new StreamWriter(manifestEntry.Open()))
                writer.Write(JsonConvert.SerializeObject(manifest));
        }
        return zipPath;
    }

    #region A — server-controlled field sanitization

    [Fact]
    public async Task 更新_恶意Name_下载路径不被带出扩展目录()
    {
        _httpMock
            .Setup(c => c.QueryExtensionsAsync(It.IsAny<ExtensionQueryDTO>(), It.IsAny<CancellationToken>()))
            .Returns((ExtensionQueryDTO _, CancellationToken __) => Task.FromResult(Page(ServerExtension("evil-id", "1.0.0", name: "..\\..\\Evil"))));

        var capturedSavePath = (string?)null;
        _httpMock
            .Setup(c => c.DownloadExtensionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string savePath, IProgress<int> __, CancellationToken ___) =>
            {
                capturedSavePath = savePath;
                CreateZip(Path.GetDirectoryName(savePath)!, Path.GetFileName(savePath),
                    new ExtensionMetadata { Id = "evil-id", Name = "evil", Version = "1.0.0" });
                return Task.FromResult(true);
            });

        using var host = CreateHost();
        await host.UpdateExtensionAsync("evil-id");

        Assert.NotNull(capturedSavePath);
        var fullPath = Path.GetFullPath(capturedSavePath!);
        var rootPath = Path.GetFullPath(_extensionsDir);
        Assert.StartsWith(rootPath, fullPath, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(_extensionsDir, "..", "..", "Evil_1.0.0.zip")));
    }

    [Theory]
    [InlineData(null, ".zip")]
    [InlineData("", ".zip")]
    [InlineData(".zip", ".zip")]
    [InlineData("zip", ".zip")]        // missing dot → defaulted
    [InlineData(".zp\\..", ".zip")]    // path chars stripped → invalid → defaulted
    public void SanitizeFileExtension_规则(string? input, string expected)
    {
        Assert.Equal(expected, GeneralExtensionHost.SanitizeFileExtension(input));
    }

    [Theory]
    [InlineData("..", "unknown")]
    [InlineData(".", "unknown")]
    [InlineData("normal-name", "normal-name")]
    public void SanitizeName_相对路径组件被中和(string input, string expected)
    {
        Assert.Equal(expected, GeneralExtensionHost.SanitizeName(input));
    }

    #endregion

    #region B — cross-process catalog lock

    [Fact]
    public async Task FileLock_独占_第二个获取者超时失败()
    {
        var lockPath = Path.Combine(_extensionsDir, "unit.lock");
        using (FileLock.Acquire(lockPath, TimeSpan.FromSeconds(1)))
        {
            // Same process: a second exclusive open must collide.
            Assert.Throws<InvalidOperationException>(
                () => FileLock.Acquire(lockPath, TimeSpan.FromMilliseconds(200)));
        }

        // After release the next acquirer succeeds immediately.
        var reacquired = FileLock.Acquire(lockPath, TimeSpan.FromSeconds(1));
        reacquired.Dispose();
    }

    [Fact]
    public async Task Catalog_锁被外部占用_写入抛出且释放后恢复()
    {
        var lockPath = Path.Combine(_extensionsDir, ".catalog.lock");
        var catalog = new ExtensionCatalog(_extensionsDir, crossProcessLockTimeout: TimeSpan.FromMilliseconds(300));

        // Simulate another process holding the catalog lock.
        using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<InvalidOperationException>(
                () => catalog.AddOrUpdateInstalledExtension(
                    new ExtensionMetadata { Id = "locked-id", Name = "locked", Version = "1.0.0" }));
        }

        // Released → write succeeds.
        catalog.AddOrUpdateInstalledExtension(
            new ExtensionMetadata { Id = "locked-id", Name = "locked", Version = "1.0.0" });
        Assert.NotNull(catalog.GetInstalledExtensionById("locked-id"));
    }

    #endregion

    #region E — download retry

    [Fact]
    public async Task 队列_首次失败重试成功_任务标记完成()
    {
        var attempts = 0;
        var savePath = Path.Combine(_extensionsDir, "retry.zip");

        using var queue = new DownloadQueueManager(
            maxDownloadAttempts: 3,
            retryDelay: TimeSpan.FromMilliseconds(10))
        {
            DownloadHandler = (id, path, _, ct) =>
            {
                attempts++;
                if (attempts == 1) return Task.FromResult(false);
                File.WriteAllText(path, "payload");
                return Task.FromResult(true);
            }
        };

        var task = new DownloadTask
        {
            Extension = new ExtensionMetadata { Id = "retry-id" },
            SavePath = savePath
        };
        queue.Enqueue(task);

        Assert.True(await task.Completion.Task);
        Assert.Equal(2, attempts);
        Assert.Equal(ExtensionUpdateStatus.UpdateSuccessful, task.Status);
    }

    [Fact]
    public async Task 队列_重试耗尽_任务失败()
    {
        var attempts = 0;
        using var queue = new DownloadQueueManager(
            maxDownloadAttempts: 2,
            retryDelay: TimeSpan.FromMilliseconds(10))
        {
            DownloadHandler = (id, path, _, ct) =>
            {
                attempts++;
                return Task.FromResult(false);
            }
        };

        var task = new DownloadTask
        {
            Extension = new ExtensionMetadata { Id = "exhaust-id" },
            SavePath = Path.Combine(_extensionsDir, "exhaust.zip")
        };
        queue.Enqueue(task);

        Assert.False(await task.Completion.Task);
        Assert.Equal(2, attempts);
        Assert.Equal(ExtensionUpdateStatus.UpdateFailed, task.Status);
    }

    #endregion

    #region F — check & apply updates

    [Fact]
    public async Task 手动检查并应用_尊重autoUpdate开关()
    {
        InstallLocal("apply-id", "apply-ext", "1.0.0", "v1");

        SetupServer(ServerExtension("apply-id", "2.0.0", name: "apply-ext"));
        _httpMock
            .Setup(c => c.DownloadExtensionAsync("apply-id", It.IsAny<string>(), It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string savePath, IProgress<int> __, CancellationToken ___) =>
            {
                CreateZip(Path.GetDirectoryName(savePath)!, Path.GetFileName(savePath),
                    new ExtensionMetadata { Id = "apply-id", Name = "apply-ext", Version = "2.0.0" });
                return Task.FromResult(true);
            });

        using var host = CreateHost();
        host.SetGlobalAutoUpdate(true); // global on…
        host.SetAutoUpdate("apply-id", false); // …but this extension opted out

        var results = await host.CheckAndApplyUpdatesAsync(respectAutoUpdateFlags: true);
        Assert.Empty(results); // skipped by flag
        Assert.Equal("1.0.0", host.ExtensionCatalog.GetInstalledExtensionById("apply-id")!.Version);

        var forced = await host.CheckAndApplyUpdatesAsync(respectAutoUpdateFlags: false);
        Assert.True(forced["apply-id"]);
        Assert.Equal("2.0.0", host.ExtensionCatalog.GetInstalledExtensionById("apply-id")!.Version);
    }

    [Fact]
    public async Task 调度器_真实定时器周期内完成自动更新()
    {
        InstallLocal("sched-id", "sched-ext", "1.0.0", "v1");
        SetupServer(ServerExtension("sched-id", "2.0.0", name: "sched-ext"));

        _httpMock
            .Setup(c => c.DownloadExtensionAsync("sched-id", It.IsAny<string>(), It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string savePath, IProgress<int> __, CancellationToken ___) =>
            {
                CreateZip(Path.GetDirectoryName(savePath)!, Path.GetFileName(savePath),
                    new ExtensionMetadata { Id = "sched-id", Name = "sched-ext", Version = "2.0.0" });
                return Task.FromResult(true);
            });

        using var host = CreateHost(o =>
        {
            o.AutoUpdateEnabled = true;
            o.AutoUpdateCheckInterval = TimeSpan.FromSeconds(1);
        });
        host.SetGlobalAutoUpdate(true);
        host.SetAutoUpdate("sched-id", true);

        // Poll for the scheduled cycle to apply the update (interval = 1s, budget = 15s).
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var current = host.ExtensionCatalog.GetInstalledExtensionById("sched-id")!.Version;
            if (current == "2.0.0") break;
            await Task.Delay(300);
        }

        Assert.Equal("2.0.0", host.ExtensionCatalog.GetInstalledExtensionById("sched-id")!.Version);
    }

    [Fact]
    public async Task 调度器_全局开关关闭_周期内不动作()
    {
        InstallLocal("off-id", "off-ext", "1.0.0", "v1");
        SetupServer(ServerExtension("off-id", "2.0.0", name: "off-ext"));

        using var host = CreateHost(o =>
        {
            o.AutoUpdateEnabled = true;
            o.AutoUpdateCheckInterval = TimeSpan.FromSeconds(1);
        });
        host.SetGlobalAutoUpdate(false); // scheduler ticks but must not act

        await Task.Delay(2500); // 2+ full ticks

        Assert.Equal("1.0.0", host.ExtensionCatalog.GetInstalledExtensionById("off-id")!.Version);
    }

    #endregion

    private void InstallLocal(string id, string name, string version, string payload)
    {
        var zip = CreateZip(Path.Combine(Path.GetTempPath(), $"ExtHardPkg_{Guid.NewGuid():N}"),
            $"{name}_{version}.zip", new ExtensionMetadata { Id = id, Name = name, Version = version });

        using var host = CreateHost();
        Assert.True(host.InstallFromLocalAsync(zip).GetAwaiter().GetResult());
    }

    private void SetupServer(params ExtensionDTO[] extensions)
    {
        _httpMock
            .Setup(c => c.QueryExtensionsAsync(It.IsAny<ExtensionQueryDTO>(), It.IsAny<CancellationToken>()))
            .Returns((ExtensionQueryDTO _, CancellationToken __) => Task.FromResult(Page(extensions)));
    }
}
