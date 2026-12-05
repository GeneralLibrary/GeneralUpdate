using System.IO.Compression;
using System.Security.Cryptography;
using GeneralUpdate.Extension.Catalog;
using GeneralUpdate.Extension.Compatibility;
using GeneralUpdate.Extension.Common.DTOs;
using GeneralUpdate.Extension.Common.Enums;
using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Core;
using GeneralUpdate.Extension.Dependencies;
using GeneralUpdate.Extension.Download;
using Moq;
using Newtonsoft.Json;

namespace ExtensionTest;

/// <summary>
/// Tests for the 11.0 host features: circular-dependency protection, downgrade protection,
/// catalog registration on local install, integrity verification (hash/signature), zip limits,
/// CheckForUpdates, rollback, scan, auto-update persistence and the queue-integrated download path.
/// Uses real sub-components with a mocked HTTP client.
/// </summary>
public class ExtensionHostFeatureTests : IDisposable
{
    private readonly string _extensionsDir;
    private readonly Mock<IExtensionHttpClient> _httpMock;
    private ExtensionHostOptions _options;

    public ExtensionHostFeatureTests()
    {
        _extensionsDir = Path.Combine(Path.GetTempPath(), $"ExtFeatureTest_{Guid.NewGuid()}");
        Directory.CreateDirectory(_extensionsDir);
        _httpMock = new Mock<IExtensionHttpClient>();
        _options = CreateOptions();
    }

    public void Dispose()
    {
        if (Directory.Exists(_extensionsDir)) Directory.Delete(_extensionsDir, true);
    }

    private ExtensionHostOptions CreateOptions(Action<ExtensionHostOptions>? configure = null)
    {
        var options = new ExtensionHostOptions
        {
            HostVersion = "1.0.0",
            ExtensionsDirectory = _extensionsDir,
            ServerUrl = "https://server.example",
            PreviousVersionBackupsToKeep = 2,
            PersistAutoUpdateSettings = true
        };
        configure?.Invoke(options);
        return options;
    }

    private GeneralExtensionHost CreateHost(Action<ExtensionHostOptions>? configure = null)
    {
        var options = configure == null ? _options : CreateOptions(configure);
        return new GeneralExtensionHost(
            options,
            _httpMock.Object,
            new ExtensionCatalog(options.CatalogPath ?? options.ExtensionsDirectory, options.SideBySideVersions),
            new VersionCompatibilityChecker(),
            new DownloadQueueManager(),
            new DependencyResolver(new ExtensionCatalog(options.CatalogPath ?? options.ExtensionsDirectory, options.SideBySideVersions)),
            new PlatformMatcher());
    }

    #region helpers

    private static ExtensionDTO ServerExtension(
        string id,
        string version,
        string? name = null,
        List<string>? dependencies = null,
        string? hash = null,
        string? signature = null,
        string? minHostVersion = null,
        DateTime? uploadTime = null)
    {
        return new ExtensionDTO
        {
            Id = id,
            Name = name ?? id,
            Version = version,
            Format = ".zip",
            Hash = hash,
            Signature = signature,
            MinHostVersion = minHostVersion,
            UploadTime = uploadTime,
            Dependencies = dependencies,
            SupportedPlatforms = TargetPlatform.All,
            Status = true
        };
    }

    private void SetupServer(params ExtensionDTO[] extensions)
    {
        _httpMock
            .Setup(c => c.QueryExtensionsAsync(It.IsAny<ExtensionQueryDTO>(), It.IsAny<CancellationToken>()))
            .Returns((ExtensionQueryDTO _, CancellationToken __) => Task.FromResult(Page(extensions)));
    }

    private static HttpResponseDTO<PagedResultDTO<ExtensionDTO>> Page(params ExtensionDTO[] items)
    {
        return PageWithTotal(items.Length, items);
    }

    private static HttpResponseDTO<PagedResultDTO<ExtensionDTO>> PageWithTotal(int totalCount, params ExtensionDTO[] items)
    {
        return new HttpResponseDTO<PagedResultDTO<ExtensionDTO>>
        {
            Code = "",
            Body = new PagedResultDTO<ExtensionDTO>
            {
                Items = items,
                TotalCount = totalCount,
                PageNumber = 1,
                PageSize = items.Length
            }
        };
    }

    private string CreatePackageZip(string fileName, string payload, ExtensionMetadata? manifest = null)
    {
        // The zip's FILE NAME drives name/version parsing — it must be exactly "{name}_{version}.zip",
        // so the GUID goes into a containing directory instead of the file name.
        var zipDir = Path.Combine(Path.GetTempPath(), $"ExtPkg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(zipDir);
        var zipPath = Path.Combine(zipDir, fileName);
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var payloadEntry = archive.CreateEntry("payload.txt");
        using (var writer = new StreamWriter(payloadEntry.Open()))
        {
            writer.Write(payload);
        }

        if (manifest != null)
        {
            var manifestEntry = archive.CreateEntry("manifest.json");
            using (var writer = new StreamWriter(manifestEntry.Open()))
            {
                writer.Write(JsonConvert.SerializeObject(manifest));
            }
        }

        return zipPath;
    }

    private void SetupDownloadWritesZip(Func<string, string> fileNameForExtensionId, string payload, ExtensionMetadata? manifest = null)
    {
        _httpMock
            .Setup(c => c.DownloadExtensionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .Returns((string id, string savePath, IProgress<int> _, CancellationToken _) =>
            {
                var zipPath = CreatePackageZip(fileNameForExtensionId(id), payload, manifest);
                File.Copy(zipPath, savePath, true);
                File.Delete(zipPath);
                return Task.FromResult(true);
            });
    }

    private ExtensionMetadata InstallLocal(string id, string name, string version, string payload, string? hash = null)
    {
        var manifest = new ExtensionMetadata { Id = id, Name = name, Version = version, Hash = hash };
        var zipPath = CreatePackageZip($"{name}_{version}.zip", payload, manifest);
        using var host = CreateHost();
        var ok = host.InstallFromLocalAsync(zipPath).GetAwaiter().GetResult();
        Assert.True(ok, "local install failed");
        File.Delete(zipPath);
        return manifest;
    }

    #endregion

    #region Circular dependency protection

    [Fact]
    public async Task Update_循环依赖_快速失败而非栈溢出()
    {
        // a → b → a, neither installed: the recursive installer must abort, not overflow.
        SetupServer(
            ServerExtension("a-id", "1.0.0", name: "a-ext", dependencies: new List<string> { "b-id" }),
            ServerExtension("b-id", "1.0.0", name: "b-ext", dependencies: new List<string> { "a-id" }));

        _httpMock
            .Setup(c => c.DownloadExtensionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        using var host = CreateHost();
        var success = await host.UpdateExtensionAsync("a-id");

        Assert.False(success);
    }

    [Fact]
    public async Task Update_自依赖_快速失败()
    {
        SetupServer(
            ServerExtension("self-id", "1.0.0", name: "self-ext", dependencies: new List<string> { "self-id" }));

        _httpMock
            .Setup(c => c.DownloadExtensionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        using var host = CreateHost();
        var success = await host.UpdateExtensionAsync("self-id");

        Assert.False(success);
    }

    #endregion

    #region Downgrade protection

    [Fact]
    public async Task Update_服务器版本更旧_默认阻止()
    {
        InstallLocal("dg-id", "dg-ext", "1.2.0", "current");

        SetupServer(ServerExtension("dg-id", "1.1.0", name: "dg-ext"));

        using var host = CreateHost();
        var statuses = new List<ExtensionUpdateEventArgs>();
        host.ExtensionUpdateStatusChanged += (_, e) => statuses.Add(e);

        var success = await host.UpdateExtensionAsync("dg-id");

        Assert.False(success);
        Assert.Contains(statuses, e => e.Status == ExtensionUpdateStatus.DowngradeBlocked);
        Assert.Equal("1.2.0", host.ExtensionCatalog.GetInstalledExtensionById("dg-id")!.Version);
    }

    [Fact]
    public async Task Update_允许降级_执行安装()
    {
        InstallLocal("dg2-id", "dg2-ext", "1.2.0", "current");

        SetupServer(ServerExtension("dg2-id", "1.1.0", name: "dg2-ext"));
        SetupDownloadWritesZip(id => $"dg2-ext_1.1.0.zip", "downgraded", new ExtensionMetadata { Id = "dg2-id", Name = "dg2-ext", Version = "1.1.0" });

        using var host = CreateHost();
        var success = await host.UpdateExtensionAsync("dg2-id", allowDowngrade: true);

        Assert.True(success);
        Assert.Equal("1.1.0", host.ExtensionCatalog.GetInstalledExtensionById("dg2-id")!.Version);
    }

    [Fact]
    public async Task Update_版本相同_返回UpToDate不重装()
    {
        InstallLocal("utd-id", "utd-ext", "1.0.0", "payload");

        var payloadPath = Path.Combine(_extensionsDir, "utd-ext", "payload.txt");
        var before = File.ReadAllText(payloadPath);

        SetupServer(ServerExtension("utd-id", "1.0.0", name: "utd-ext"));

        using var host = CreateHost();
        var statuses = new List<ExtensionUpdateEventArgs>();
        host.ExtensionUpdateStatusChanged += (_, e) => statuses.Add(e);

        var success = await host.UpdateExtensionAsync("utd-id");

        Assert.True(success);
        Assert.Contains(statuses, e => e.Status == ExtensionUpdateStatus.AlreadyUpToDate);
        Assert.Equal(before, File.ReadAllText(payloadPath)); // untouched
        _httpMock.Verify(
            c => c.DownloadExtensionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    #endregion

    #region Local install & catalog registration

    [Fact]
    public async Task 本地安装_写入manifest_重启后仍可见()
    {
        var manifest = new ExtensionMetadata { Id = "local-1", Name = "local-ext", Version = "1.0.0" };
        var zipPath = CreatePackageZip("local-ext_1.0.0.zip", "hello", manifest);

        using (var host = CreateHost())
        {
            Assert.True(await host.InstallExtensionAsync(zipPath));
        }

        File.Delete(zipPath);

        // Simulate restart: a fresh catalog over the same directory must see the extension.
        var catalog = new ExtensionCatalog(_extensionsDir);
        catalog.LoadInstalledExtensions();
        var loaded = catalog.GetInstalledExtensionById("local-1");
        Assert.NotNull(loaded);
        Assert.Equal("1.0.0", loaded!.Version);
        Assert.True(Directory.Exists(Path.Combine(_extensionsDir, "local-ext")));
    }

    [Fact]
    public async Task 本地安装_带期望Hash_Hash不符抛出()
    {
        var zipPath = CreatePackageZip("h-ext_1.0.0.zip", "hello", new ExtensionMetadata { Id = "h-1", Name = "h-ext", Version = "1.0.0" });

        using var host = CreateHost();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.InstallFromLocalAsync(zipPath, expectedSha256: new string('0', 64)));

        Assert.Empty(host.ExtensionCatalog.GetInstalledExtensions());
    }

    [Fact]
    public async Task 本地安装_带期望Hash_Hash一致则安装()
    {
        var zipPath = CreatePackageZip("h2-ext_1.0.0.zip", "hello", new ExtensionMetadata { Id = "h2-1", Name = "h2-ext", Version = "1.0.0" });
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zipPath))).ToLowerInvariant();

        using var host = CreateHost();
        Assert.True(await host.InstallFromLocalAsync(zipPath, expectedSha256: sha));
        Assert.NotNull(host.ExtensionCatalog.GetInstalledExtensionById("h2-1"));
    }

    [Fact]
    public async Task 本地安装_文件不存在_返回False()
    {
        using var host = CreateHost();
        var ok = await host.InstallFromLocalAsync(Path.Combine(_extensionsDir, "missing.zip"));
        Assert.False(ok);
    }

    [Fact]
    public async Task 更新时UploadTime保留服务器值()
    {
        var serverTime = new DateTime(2026, 1, 15, 8, 30, 0, DateTimeKind.Utc);
        SetupServer(ServerExtension("ut-id", "1.1.0", name: "ut-ext", uploadTime: serverTime));
        SetupDownloadWritesZip(_ => "ut-ext_1.1.0.zip", "payload", new ExtensionMetadata { Id = "ut-id", Name = "ut-ext", Version = "1.1.0" });

        using var host = CreateHost();
        Assert.True(await host.UpdateExtensionAsync("ut-id"));

        var metadata = host.ExtensionCatalog.GetInstalledExtensionById("ut-id");
        Assert.NotNull(metadata);
        Assert.Equal(serverTime, metadata!.UploadTime);
    }

    #endregion

    #region Package integrity

    [Fact]
    public async Task 更新_Hash校验失败_安装中止且包被删除()
    {
        SetupServer(ServerExtension("hash-id", "1.0.0", name: "hash-ext", hash: new string('a', 64)));
        SetupDownloadWritesZip(_ => "hash-ext_1.0.0.zip", "payload", new ExtensionMetadata { Id = "hash-id", Name = "hash-ext", Version = "1.0.0" });

        using var host = CreateHost();
        var success = await host.UpdateExtensionAsync("hash-id");

        Assert.False(success);
        Assert.Null(host.ExtensionCatalog.GetInstalledExtensionById("hash-id"));
        Assert.False(File.Exists(Path.Combine(_extensionsDir, "hash-ext_1.0.0.zip")));
    }

    [Fact]
    public async Task 更新_签名校验启用_有效签名通过()
    {
        // Build the signed package first so the hash and signature match its bytes.
        var manifest = new ExtensionMetadata { Id = "sig-id", Name = "sig-ext", Version = "1.0.0" };
        var zipPath = CreatePackageZip("sig-ext_1.0.0.zip", "payload", manifest);

        using var rsa = RSA.Create(2048);
        var publicKeyXml = PublicKeyToXml(rsa.ExportParameters(false));
        var signature = GeneralUpdate.Extension.Utilities.PackageSignatureVerifier.Sign(zipPath, rsa);

        // Serve hash + signature of the exact package bytes.
        _httpMock
            .Setup(c => c.QueryExtensionsAsync(It.IsAny<ExtensionQueryDTO>(), It.IsAny<CancellationToken>()))
            .Returns((ExtensionQueryDTO _, CancellationToken __) => Task.FromResult(Page(ServerExtension(
                "sig-id", "1.0.0", name: "sig-ext",
                hash: Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zipPath))).ToLowerInvariant(),
                signature: signature))));

        _httpMock
            .Setup(c => c.DownloadExtensionAsync("sig-id", It.IsAny<string>(), It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string savePath, IProgress<int> __, CancellationToken ___) =>
            {
                File.Copy(zipPath, savePath, true);
                return Task.FromResult(true);
            });

        using var host = CreateHost(o => o.SigningPublicKey = publicKeyXml);
        var success = await host.UpdateExtensionAsync("sig-id");

        Assert.True(success);
        File.Delete(zipPath);
    }

    [Fact]
    public async Task 更新_签名校验启用_签名缺失拒绝()
    {
        SetupServer(ServerExtension("sig2-id", "1.0.0", name: "sig2-ext"));
        SetupDownloadWritesZip(_ => "sig2-ext_1.0.0.zip", "payload", new ExtensionMetadata { Id = "sig2-id", Name = "sig2-ext", Version = "1.0.0" });

        using (var rsa = RSA.Create(2048))
        {
            var publicKeyXml = "<RSAKeyValue>" +
                $"<Modulus>{Convert.ToBase64String(rsa.ExportParameters(false).Modulus!)}</Modulus>" +
                $"<Exponent>{Convert.ToBase64String(rsa.ExportParameters(false).Exponent!)}</Exponent>" +
                "</RSAKeyValue>";

            using var host = CreateHost(o => o.SigningPublicKey = publicKeyXml);
            var success = await host.UpdateExtensionAsync("sig2-id");
            Assert.False(success);
        }
    }

    private static string PublicKeyToXml(RSAParameters parameters)
    {
        return "<RSAKeyValue>" +
               $"<Modulus>{Convert.ToBase64String(parameters.Modulus!)}</Modulus>" +
               $"<Exponent>{Convert.ToBase64String(parameters.Exponent!)}</Exponent>" +
               "</RSAKeyValue>";
    }

    #endregion

    #region Zip limits

    [Fact]
    public async Task 安装_条目数超限_整体失败()
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}_two.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "one.txt", "two.txt" })
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write("content");
            }
        }

        using var host = CreateHost(o => o.MaxArchiveEntries = 1);
        var ok = await host.InstallFromLocalAsync(zipPath);

        Assert.False(ok);
        Assert.Empty(host.ExtensionCatalog.GetInstalledExtensions());
        Assert.False(File.Exists(Path.Combine(_extensionsDir, "two", "two.txt"))); // no partial extraction
        File.Delete(zipPath);
    }

    [Fact]
    public async Task 安装_解压总量超限_整体失败()
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}_big.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("big.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write(new string('x', 1000));
        }

        using var host = CreateHost(o => o.MaxUncompressedBytes = 10);
        var ok = await host.InstallFromLocalAsync(zipPath);

        Assert.False(ok);
        File.Delete(zipPath);
    }

    [Fact]
    public async Task 安装_ZipSlip_整体失败而非部分安装()
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}_evil.zip");
        var extractionRoot = _extensionsDir;
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var legit = archive.CreateEntry("legit.dll");
            using (var writer = new StreamWriter(legit.Open()))
                writer.Write("legit");

            var traversal = archive.CreateEntry("..\\evil.dll");
            using (var writer = new StreamWriter(traversal.Open()))
                writer.Write("evil");
        }

        using var host = CreateHost();
        var ok = await host.InstallFromLocalAsync(zipPath);

        // 11.0 behavior: a traversal entry aborts the whole extraction.
        Assert.False(ok);
        Assert.False(File.Exists(Path.Combine(extractionRoot, "evil.dll")));
        Assert.False(File.Exists(Path.Combine(extractionRoot, "legit.dll")));
        File.Delete(zipPath);
    }

    #endregion

    #region CheckForUpdates & pagination

    [Fact]
    public async Task CheckForUpdates_仅返回更新且兼容的扩展()
    {
        InstallLocal("up-1", "up-one", "1.0.0", "a");

        using var host = CreateHost();
        host.ExtensionCatalog.AddOrUpdateInstalledExtension(
            new ExtensionMetadata { Id = "up-2", Name = "up-two", Version = "1.0.0" });
        host.ExtensionCatalog.AddOrUpdateInstalledExtension(
            new ExtensionMetadata { Id = "up-3", Name = "up-three", Version = "2.0.0" });

        SetupServer(
            ServerExtension("up-1", "1.2.0", name: "up-one"),                            // newer → returned
            ServerExtension("up-2", "9.0.0", name: "up-two", minHostVersion: "99.0.0"), // incompatible → filtered
            ServerExtension("up-3", "1.0.0", name: "up-three"));                         // older → ignored

        var events = new List<ExtensionUpdatesCheckedEventArgs>();
        host.ExtensionUpdatesChecked += (_, e) => events.Add(e);

        var updates = await host.CheckForUpdatesAsync();

        var update = Assert.Single(updates);
        Assert.Equal("up-1", update.ExtensionId);
        Assert.Equal("1.2.0", update.AvailableVersion);
        Assert.Equal("1.0.0", update.InstalledVersion);
        Assert.Single(events);
    }

    [Fact]
    public async Task QueryAll_自动翻页直至取完()
    {
        var calls = 0;
        _httpMock
            .Setup(c => c.QueryExtensionsAsync(It.IsAny<ExtensionQueryDTO>(), It.IsAny<CancellationToken>()))
            .Returns((ExtensionQueryDTO query, CancellationToken _) =>
            {
                calls++;
                var items = query.PageNumber switch
                {
                    1 => new[] { ServerExtension("p-1", "1.0.0") },
                    2 => new[] { ServerExtension("p-2", "1.0.0") },
                    _ => Array.Empty<ExtensionDTO>()
                };
                return Task.FromResult(PageWithTotal(2, items));
            });

        using var host = CreateHost();
        var all = new List<ExtensionDTO>();
        await foreach (var dto in host.QueryAllExtensionsAsync(new ExtensionQueryDTO { PageSize = 1 }))
        {
            all.Add(dto);
        }

        Assert.Equal(2, all.Count);
        Assert.Equal(3, calls); // two full pages + one empty terminator page
    }

    #endregion

    #region Rollback & retention

    [Fact]
    public async Task Rollback_回滚到保留的上一版本()
    {
        InstallLocal("rb-id", "rb-ext", "1.0.0", "v1-payload");
        InstallLocal("rb-id", "rb-ext", "2.0.0", "v2-payload");

        using var host = CreateHost();
        Assert.Equal("2.0.0", host.ExtensionCatalog.GetInstalledExtensionById("rb-id")!.Version);

        var success = await host.RollbackToAsync("rb-id", "1.0.0");

        Assert.True(success);
        Assert.Equal("1.0.0", host.ExtensionCatalog.GetInstalledExtensionById("rb-id")!.Version);
        Assert.Equal("v1-payload", File.ReadAllText(Path.Combine(_extensionsDir, "rb-ext", "payload.txt")));
    }

    [Fact]
    public async Task Rollback_未指定版本_回滚到最近备份()
    {
        InstallLocal("rb2-id", "rb2-ext", "1.0.0", "v1");
        InstallLocal("rb2-id", "rb2-ext", "2.0.0", "v2");

        using var host = CreateHost();
        var success = await host.RollbackToAsync("rb2-id");

        Assert.True(success);
        Assert.Equal("1.0.0", host.ExtensionCatalog.GetInstalledExtensionById("rb2-id")!.Version);
    }

    [Fact]
    public async Task Rollback_无可用备份_返回False()
    {
        InstallLocal("rb3-id", "rb3-ext", "1.0.0", "v1");

        using var host = CreateHost();
        var success = await host.RollbackToAsync("rb3-id");

        Assert.False(success);
    }

    [Fact]
    public async Task 备份保留策略_只保留N份()
    {
        using (var host = CreateHost(o => o.PreviousVersionBackupsToKeep = 1))
        {
            // Install through this host instance so its retention policy applies.
            var z1 = CreatePackageZip("keep-ext_1.0.0.zip", "v1", new ExtensionMetadata { Id = "keep-id", Name = "keep-ext", Version = "1.0.0" });
            var z2 = CreatePackageZip("keep-ext_2.0.0.zip", "v2", new ExtensionMetadata { Id = "keep-id", Name = "keep-ext", Version = "2.0.0" });
            var z3 = CreatePackageZip("keep-ext_3.0.0.zip", "v3", new ExtensionMetadata { Id = "keep-id", Name = "keep-ext", Version = "3.0.0" });

            Assert.True(await host.InstallFromLocalAsync(z1));
            Assert.True(await host.InstallFromLocalAsync(z2));
            Assert.True(await host.InstallFromLocalAsync(z3));

            File.Delete(z1);
            File.Delete(z2);
            File.Delete(z3);
        }

        var backupRoot = Path.Combine(_extensionsDir, ".backup");
        var backups = Directory.GetDirectories(backupRoot, "keep-ext_*");
        Assert.Single(backups);
        Assert.Contains("2.0.0", Path.GetFileName(backups[0])); // newest previous version kept
    }

    [Fact]
    public async Task SideBySide_版本独立目录与激活切换()
    {
        var manifest1 = new ExtensionMetadata { Id = "sbs-id", Name = "sbs-ext", Version = "1.0.0" };
        var manifest2 = new ExtensionMetadata { Id = "sbs-id", Name = "sbs-ext", Version = "2.0.0" };
        var z1 = CreatePackageZip("sbs-ext_1.0.0.zip", "v1", manifest1);
        var z2 = CreatePackageZip("sbs-ext_2.0.0.zip", "v2", manifest2);

        using (var host = CreateHost(o => o.SideBySideVersions = true))
        {
            Assert.True(await host.InstallFromLocalAsync(z1));
            Assert.True(await host.InstallFromLocalAsync(z2));

            Assert.True(Directory.Exists(Path.Combine(_extensionsDir, "sbs-ext", "1.0.0")));
            Assert.True(Directory.Exists(Path.Combine(_extensionsDir, "sbs-ext", "2.0.0")));
            Assert.Equal("2.0.0", host.ExtensionCatalog.GetInstalledExtensionById("sbs-id")!.Version);

            Assert.True(await host.RollbackToAsync("sbs-id", "1.0.0"));
            Assert.Equal("1.0.0", host.ExtensionCatalog.GetInstalledExtensionById("sbs-id")!.Version);
        }

        // Fresh catalog load picks the version designated by the .active pointer.
        var catalog = new ExtensionCatalog(_extensionsDir, sideBySideVersions: true);
        catalog.LoadInstalledExtensions();
        Assert.Equal("1.0.0", catalog.GetInstalledExtensionById("sbs-id")!.Version);

        File.Delete(z1);
        File.Delete(z2);
    }

    #endregion

    #region Scan

    [Fact]
    public async Task Scan_发现并修复问题()
    {
        // The manifest lives inside the install directory, so a "catalog entry with missing
        // directory" can only exist in an in-memory catalog — use one host for the whole test.
        using var host = CreateHost(o => o.PreviousVersionBackupsToKeep = 0);

        // 1. catalog entry whose directory is missing
        host.ExtensionCatalog.AddOrUpdateInstalledExtension(
            new ExtensionMetadata { Id = "ghost-id", Name = "ghost-ext", Version = "1.0.0" });
        Directory.Delete(Path.Combine(_extensionsDir, "ghost-ext"), true);

        // 2. orphan directory without a manifest
        var orphanDir = Path.Combine(_extensionsDir, "orphan-ext");
        Directory.CreateDirectory(orphanDir);
        File.WriteAllText(Path.Combine(orphanDir, "junk.txt"), "junk");

        // 3. leftover package in the extensions root (backdated past the freshness window —
        //    recent files are treated as in-flight downloads and skipped by the scan)
        var leftoverPath = Path.Combine(_extensionsDir, "leftover_1.0.0.zip");
        File.WriteAllText(leftoverPath, "zip");
        File.SetLastWriteTimeUtc(leftoverPath, DateTime.UtcNow - TimeSpan.FromMinutes(11));

        var report = await host.ScanAsync();

        Assert.Equal(1, report.InstalledCount); // only ghost-id (the orphan has no manifest)
        Assert.Contains(report.Issues, i => i.IssueType == ExtensionHealthIssueType.DirectoryMissing);
        Assert.Contains(report.Issues, i => i.IssueType == ExtensionHealthIssueType.OrphanDirectory);
        Assert.Contains(report.Issues, i => i.IssueType == ExtensionHealthIssueType.LeftoverPackage);

        var repairReport = await host.ScanAsync(repair: true);

        Assert.All(repairReport.Issues, i => Assert.True(i.Repaired));
        Assert.False(Directory.Exists(orphanDir));
        Assert.False(File.Exists(Path.Combine(_extensionsDir, "leftover_1.0.0.zip")));
        Assert.Null(host.ExtensionCatalog.GetInstalledExtensionById("ghost-id")); // stale entry removed
    }

    #endregion

    #region Auto-update settings

    [Fact]
    public async Task 自动更新设置_持久化与恢复()
    {
        InstallLocal("au-id", "au-ext", "1.0.0", "payload");

        using (var host = CreateHost())
        {
            host.SetGlobalAutoUpdate(true);
            host.SetAutoUpdate("au-id", false);
        }

        using (var host2 = CreateHost())
        {
            Assert.True(host2.IsGlobalAutoUpdateEnabled());
            // Per-extension false overrides the global true.
            Assert.False(host2.IsAutoUpdateEnabled("au-id"));
            // Unset extensions follow the global switch.
            Assert.True(host2.IsAutoUpdateEnabled("other-id"));
        }
    }

    [Fact]
    public async Task 自动更新调度_可启停且不与选项冲突()
    {
        using var host = CreateHost(o =>
        {
            o.AutoUpdateEnabled = false;
            o.AutoUpdateCheckInterval = TimeSpan.FromMinutes(5);
        });

        Assert.False(host.IsGlobalAutoUpdateEnabled());
        host.StartAutoUpdate();   // no-op safe
        host.StartAutoUpdate();   // idempotent
        host.StopAutoUpdate();
        host.StopAutoUpdate();    // idempotent

        // The scheduler gated by the global switch must not update anything when disabled.
        Assert.False(host.IsGlobalAutoUpdateEnabled());
    }

    #endregion

    #region Queue-integrated downloads

    [Fact]
    public async Task 下载_通过队列完成并发出Download阶段事件()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _httpMock
            .Setup(c => c.DownloadExtensionAsync("dl-id", It.IsAny<string>(), It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string savePath, IProgress<int> _, CancellationToken __) =>
            {
                await gate.Task;
                await File.WriteAllTextAsync(savePath, "content");
                return true;
            });

        using var host = CreateHost();
        var events = new List<ExtensionUpdateEventArgs>();
        host.ExtensionUpdateStatusChanged += (_, e) => events.Add(e);

        var downloadTask = host.DownloadExtensionAsync("dl-id", Path.Combine(_extensionsDir, "dl.zip"));
        gate.SetResult();

        Assert.True(await downloadTask);
        Assert.Equal("content", File.ReadAllText(Path.Combine(_extensionsDir, "dl.zip")));
        Assert.All(events, e => Assert.Equal(ExtensionUpdatePhase.Download, e.Phase));
    }

    [Fact]
    public async Task 下载_同Id并发去重_抛出异常()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _httpMock
            .Setup(c => c.DownloadExtensionAsync("dup-id", It.IsAny<string>(), It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string savePath, IProgress<int> _, CancellationToken __) =>
            {
                await gate.Task;
                await File.WriteAllTextAsync(savePath, "content");
                return true;
            });

        using var host = CreateHost();
        var first = host.DownloadExtensionAsync("dup-id", Path.Combine(_extensionsDir, "a.zip"));

        // Async methods capture pre-await exceptions in the returned task.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.DownloadExtensionAsync("dup-id", Path.Combine(_extensionsDir, "b.zip")));

        gate.SetResult();
        Assert.True(await first);
    }

    [Fact]
    public async Task 下载_取消后返回False()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _httpMock
            .Setup(c => c.DownloadExtensionAsync("cancel-id", It.IsAny<string>(), It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, IProgress<int> _, CancellationToken ct) =>
            {
                // Simulate an in-flight download that observes cancellation.
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                ct.Register(() => tcs.TrySetResult(false));
                return Task.WhenAny(tcs.Task, Task.Delay(2000)).ContinueWith(_ => ct.IsCancellationRequested ? false : !gate.Task.IsCompleted ? true : true);
            });

        using var host = CreateHost();
        var downloadTask = host.DownloadExtensionAsync("cancel-id", Path.Combine(_extensionsDir, "c.zip"));

        host.CancelDownload("cancel-id");
        var success = await downloadTask;

        Assert.False(success);
        gate.TrySetResult();
    }

    #endregion
}
