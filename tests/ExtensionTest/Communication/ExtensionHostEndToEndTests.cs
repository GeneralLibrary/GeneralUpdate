using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using GeneralUpdate.Extension.Catalog;
using GeneralUpdate.Extension.Compatibility;
using GeneralUpdate.Extension.Common.DTOs;
using GeneralUpdate.Extension.Common.Enums;
using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Communication;
using GeneralUpdate.Extension.Core;
using GeneralUpdate.Extension.Dependencies;
using GeneralUpdate.Extension.Download;
using Newtonsoft.Json;

namespace ExtensionTest;

/// <summary>
/// TRUE end-to-end tests: the host talks to a real local TCP server over real HTTP sockets
/// (no mocked HTTP layer). Covers the full pipeline — query, check-for-updates, download with
/// resume, hash + signature verification, install, rollback, re-update, scan repair and uninstall.
/// The client is created with UseProxy disabled so a system-wide proxy on the test machine
/// cannot intercept 127.0.0.1 traffic.
/// </summary>
public class ExtensionHostEndToEndTests : IDisposable
{
    private readonly FakeExtensionServer _server;
    private readonly string _extensionsDir;
    private readonly string _rsaKeyXml;
    private readonly RSA _rsa;

    public ExtensionHostEndToEndTests()
    {
        _server = new FakeExtensionServer();
        _server.Start().GetAwaiter().GetResult();

        _extensionsDir = Path.Combine(Path.GetTempPath(), $"ExtE2E_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_extensionsDir);

        _rsa = RSA.Create(2048);
        var parameters = _rsa.ExportParameters(false);
        _rsaKeyXml = "<RSAKeyValue>" +
                     $"<Modulus>{Convert.ToBase64String(parameters.Modulus!)}</Modulus>" +
                     $"<Exponent>{Convert.ToBase64String(parameters.Exponent!)}</Exponent>" +
                     "</RSAKeyValue>";
    }

    public void Dispose()
    {
        _rsa.Dispose();
        _server.Dispose();
        try { if (Directory.Exists(_extensionsDir)) Directory.Delete(_extensionsDir, true); } catch { }
    }

    /// <summary>
    /// Builds the server-side package: payload + manifest (Id/Name/Version only).
    /// The package Hash/Signature live in the SERVER metadata — computed over the final zip
    /// bytes by the caller (a manifest cannot carry a hash of its own containing file).
    /// </summary>
    private string CreateSignedPackageZip(string name, string version, string payload)
    {
        var zipDir = Path.Combine(Path.GetTempPath(), $"ExtE2EPkg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(zipDir);
        var zipPath = Path.Combine(zipDir, $"{name}_{version}.zip");

        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var payloadEntry = archive.CreateEntry("payload.txt");
            using (var writer = new StreamWriter(payloadEntry.Open()))
                writer.Write(payload);

            var manifestEntry = archive.CreateEntry("manifest.json");
            using (var writer = new StreamWriter(manifestEntry.Open()))
            {
                writer.Write(JsonConvert.SerializeObject(new ExtensionMetadata
                {
                    Id = "e2e-alpha",
                    Name = name,
                    Version = version
                }));
            }
        }

        return zipPath;
    }

    private GeneralExtensionHost CreateHost(Action<ExtensionHostOptions>? configure = null)
    {
        var options = new ExtensionHostOptions
        {
            HostVersion = "1.0.0",
            ServerUrl = _server.BaseUrl,
            ExtensionsDirectory = _extensionsDir,
            SigningPublicKey = _rsaKeyXml,
            PreviousVersionBackupsToKeep = 2
        };
        configure?.Invoke(options);

        var catalog = new ExtensionCatalog(options.ExtensionsDirectory, options.SideBySideVersions);
        var httpClient = new ExtensionHttpClient(
            options.ServerUrl,
            scheme: null,
            token: null,
            new HttpClient(new HttpClientHandler { UseProxy = false }), // direct: system proxy must not intercept localhost
            ownsHttpClient: false);

        return new GeneralExtensionHost(
            options,
            httpClient,
            catalog,
            new VersionCompatibilityChecker(),
            new DownloadQueueManager(),
            new DependencyResolver(catalog),
            new PlatformMatcher());
    }

    [Fact]
    public async Task 端到端_全生命周期_真实HTTP()
    {
        // --- Server-side package: e2e-alpha v1.0.0 with hash + signature ---
        var serverZipPath = CreateSignedPackageZip("e2e-alpha", "1.0.0", "server-payload-v1");
        var serverPackageBytes = await File.ReadAllBytesAsync(serverZipPath);
        var serverHash = Convert.ToHexString(SHA256.HashData(serverPackageBytes)).ToLowerInvariant();
        var serverSignature = GeneralUpdate.Extension.Utilities.PackageSignatureVerifier.Sign(serverZipPath, _rsa);
        _server.RegisterDownload("e2e-alpha", serverPackageBytes);
        _server.RegisterExtensions(new[]
        {
            new ExtensionDTO
            {
                Id = "e2e-alpha", Name = "e2e-alpha", Version = "1.0.0", Format = ".zip",
                Hash = serverHash, Signature = serverSignature,
                SupportedPlatforms = TargetPlatform.All, Status = true
            },
            new ExtensionDTO
            {
                Id = "e2e-beta", Name = "e2e-beta", Version = "2.0.0",
                SupportedPlatforms = TargetPlatform.All, Status = true
            }
        });

        using var host = CreateHost();

        // 1. Local bootstrap install of v0.9.0 (offline path with explicit hash)
        // The package FILE NAME must stay exactly "{name}_{version}.zip" (name/version parsing),
        // so the GUID goes into the containing directory.
        var bootZipDir = Path.Combine(Path.GetTempPath(), $"ExtE2EBoot_{Guid.NewGuid():N}");
        Directory.CreateDirectory(bootZipDir);
        var bootZip = Path.Combine(bootZipDir, "e2e-alpha_0.9.0.zip");
        using (var archive = ZipFile.Open(bootZip, ZipArchiveMode.Create))
        {
            var payloadEntry = archive.CreateEntry("payload.txt");
            using (var writer = new StreamWriter(payloadEntry.Open()))
                writer.Write("local-payload-v09");
            var manifestEntry = archive.CreateEntry("manifest.json");
            using (var writer = new StreamWriter(manifestEntry.Open()))
                writer.Write(JsonConvert.SerializeObject(new ExtensionMetadata
                { Id = "e2e-alpha", Name = "e2e-alpha", Version = "0.9.0" }));
        }
        var bootHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(bootZip))).ToLowerInvariant();
        Assert.True(await host.InstallFromLocalAsync(bootZip, bootHash));
        Assert.Equal("0.9.0", host.ExtensionCatalog.GetInstalledExtensionById("e2e-alpha")!.Version);

        // 2. Query over real HTTP
        var all = new List<ExtensionDTO>();
        await foreach (var dto in host.QueryAllExtensionsAsync())
            all.Add(dto);
        Assert.Equal(2, all.Count);

        // 3. CheckForUpdates over real HTTP
        var updates = await host.CheckForUpdatesAsync();
        var update = Assert.Single(updates);
        Assert.Equal("e2e-alpha", update.ExtensionId);
        Assert.Equal("1.0.0", update.AvailableVersion);

        // 4. Full update: download (real socket) → hash → signature → install
        var events = new List<ExtensionUpdateEventArgs>();
        host.ExtensionUpdateStatusChanged += (_, e) => events.Add(e);
        Assert.True(await host.UpdateExtensionAsync("e2e-alpha"));
        Assert.Equal("1.0.0", host.ExtensionCatalog.GetInstalledExtensionById("e2e-alpha")!.Version);
        Assert.Equal("server-payload-v1", await File.ReadAllTextAsync(Path.Combine(_extensionsDir, "e2e-alpha", "payload.txt")));
        Assert.Contains(events, e => e.Status == ExtensionUpdateStatus.UpdateSuccessful && e.Phase == ExtensionUpdatePhase.Install);
        Assert.Contains(events, e => e.Phase == ExtensionUpdatePhase.Download && e.Status == ExtensionUpdateStatus.Updating);

        // 5. Rollback to the retained v0.9.0 backup
        Assert.True(await host.RollbackToAsync("e2e-alpha"));
        Assert.Equal("0.9.0", host.ExtensionCatalog.GetInstalledExtensionById("e2e-alpha")!.Version);
        Assert.Equal("local-payload-v09", await File.ReadAllTextAsync(Path.Combine(_extensionsDir, "e2e-alpha", "payload.txt")));

        // 6. Roll forward again (server 1.0.0 > rolled-back 0.9.0)
        Assert.True(await host.UpdateExtensionAsync("e2e-alpha"));
        Assert.Equal("1.0.0", host.ExtensionCatalog.GetInstalledExtensionById("e2e-alpha")!.Version);

        // 7. Health scan with repair (leftover downloaded packages in the root).
        // Backdate the leftover so it falls outside the in-flight-download freshness window.
        var leftoverZip = Path.Combine(_extensionsDir, "e2e-alpha_1.0.0.zip");
        File.SetLastWriteTimeUtc(leftoverZip, DateTime.UtcNow - TimeSpan.FromMinutes(11));
        var scan = await host.ScanAsync(repair: true);
        Assert.True(scan.Issues.Count == 0 || scan.Issues.All(i => i.Repaired));
        Assert.False(File.Exists(Path.Combine(_extensionsDir, "e2e-alpha_1.0.0.zip")));

        // 8. Uninstall
        Assert.True(await host.UninstallExtensionAsync("e2e-alpha"));
        Assert.Null(host.ExtensionCatalog.GetInstalledExtensionById("e2e-alpha"));
        Assert.False(Directory.Exists(Path.Combine(_extensionsDir, "e2e-alpha")));

        // 9. Restart resilience: a fresh catalog over the same directory still resolves the state
        var freshCatalog = new ExtensionCatalog(_extensionsDir);
        freshCatalog.LoadInstalledExtensions();
        Assert.Null(freshCatalog.GetInstalledExtensionById("e2e-alpha"));

        File.Delete(bootZip);
        File.Delete(serverZipPath);
    }

    [Fact]
    public async Task 端到端_断点续传_真实206响应()
    {
        // 128 KiB deterministic payload; client resumes from a half-written file.
        var payload = new byte[128 * 1024];
        new Random(42).NextBytes(payload);
        _server.RegisterDownload("resume-ext", payload);

        var savePath = Path.Combine(_extensionsDir, "resume.zip");
        await File.WriteAllBytesAsync(savePath, payload.Take(payload.Length / 2).ToArray()); // 64 KiB partial

        using var host = CreateHost();
        var progress = new List<int>();
        Assert.True(await host.DownloadExtensionAsync("resume-ext", savePath));

        var actual = await File.ReadAllBytesAsync(savePath);
        Assert.Equal(payload, actual);
    }

    [Fact]
    public async Task 端到端_服务器忽略Range_从头重下而非追加()
    {
        var payload = Encoding.UTF8.GetBytes(new string('B', 64 * 1024));
        _server.RegisterDownload("norange-ext", payload, honorRange: false);

        var savePath = Path.Combine(_extensionsDir, "norange.zip");
        await File.WriteAllBytesAsync(savePath, Encoding.UTF8.GetBytes("STALE")); // 5-byte stale partial

        using var host = CreateHost();
        Assert.True(await host.DownloadExtensionAsync("norange-ext", savePath));

        var actual = await File.ReadAllBytesAsync(savePath);
        Assert.Equal(payload, actual); // exactly the server payload — no appended garbage
    }

    /// <summary>
    /// Minimal HTTP/1.1 server on a random loopback port, supporting /Query, /Download/{id}
    /// with optional Range handling. Connection: close per request keeps parsing trivial.
    /// </summary>
    private sealed class FakeExtensionServer : IDisposable
    {
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private readonly Dictionary<string, byte[]> _downloads = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _ignoreRange = new(StringComparer.OrdinalIgnoreCase);
        private ExtensionDTO[] _extensions = Array.Empty<ExtensionDTO>();

        public string BaseUrl { get; private set; } = string.Empty;

        public void RegisterDownload(string id, byte[] content, bool honorRange = true)
        {
            _downloads[id] = content;
            if (!honorRange) _ignoreRange.Add(id);
        }

        public void RegisterExtensions(ExtensionDTO[] extensions) => _extensions = extensions;

        public async Task Start()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";

            _cts = new CancellationTokenSource();
            _ = AcceptLoopAsync(_cts.Token);
            await Task.CompletedTask;
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener!.AcceptTcpClientAsync(ct); }
                catch (OperationCanceledException) { break; }

                _ = HandleClientAsync(client, ct);
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                try
                {
                    var request = await ReadRequestAsync(stream, ct);
                    if (request == null) return;

                    var (method, path, headers) = request.Value;
                    var (status, contentType, body, extraHeaders) = Route(method, path, headers);

                    var sb = new StringBuilder();
                    sb.Append($"HTTP/1.1 {status}\r\n");
                    sb.Append($"Content-Type: {contentType}\r\n");
                    sb.Append($"Content-Length: {body.Length}\r\n");
                    foreach (var (k, v) in extraHeaders) sb.Append($"{k}: {v}\r\n");
                    sb.Append("Connection: close\r\n\r\n");

                    var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
                    await stream.WriteAsync(headerBytes, ct);
                    await stream.WriteAsync(body, ct);
                    await stream.FlushAsync(ct);
                }
                catch
                {
                    // test server — swallow per-connection failures
                }
            }
        }

        private (int Status, string ContentType, byte[] Body, List<(string, string)> Extra) Route(
            string method, string path, Dictionary<string, string> headers)
        {
            var extra = new List<(string, string)>();

            if (path.StartsWith("/Query", StringComparison.Ordinal) && method is "GET" or "POST")
            {
                var json = JsonConvert.SerializeObject(new
                {
                    Code = "",
                    Message = "",
                    Body = new { Items = _extensions, TotalCount = _extensions.Length, PageNumber = 1, PageSize = _extensions.Length }
                });
                return (200, "application/json", Encoding.UTF8.GetBytes(json), extra);
            }

            if (path.StartsWith("/Download/", StringComparison.Ordinal))
            {
                var id = path.Substring("/Download/".Length);
                if (!_downloads.TryGetValue(id, out var content))
                {
                    return (404, "text/plain", Encoding.ASCII.GetBytes("not found"), extra);
                }

                if (!_ignoreRange.Contains(id) &&
                    headers.TryGetValue("Range", out var range) &&
                    range.StartsWith("bytes=", StringComparison.Ordinal))
                {
                    var startText = range.Substring(6).TrimEnd('-');
                    if (long.TryParse(startText, out var start) && start > 0 && start < content.Length)
                    {
                        var remaining = content.Skip((int)start).ToArray();
                        extra.Add(("Content-Range", $"bytes {start}-{content.Length - 1}/{content.Length}"));
                        return (206, "application/octet-stream", remaining, extra);
                    }

                    extra.Add(("Content-Range", $"bytes */{content.Length}"));
                    return (416, "text/plain", Array.Empty<byte>(), extra);
                }

                return (200, "application/octet-stream", content, extra);
            }

            return (404, "text/plain", Encoding.ASCII.GetBytes("not found"), extra);
        }

        private static async Task<(string Method, string Path, Dictionary<string, string> Headers)?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new MemoryStream();
            var chunk = new byte[4096];

            // Read until end of headers
            var headerEnd = -1L;
            while (true)
            {
                if (buffer.Length > 64 * 1024) return null; // safety cap
                var read = await stream.ReadAsync(chunk, ct);
                if (read == 0) return null;
                buffer.Write(chunk, 0, read);

                var bytes = buffer.ToArray();
                var raw = Encoding.ASCII.GetString(bytes);
                var idx = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (idx >= 0)
                {
                    headerEnd = idx + 4;
                    break;
                }
            }

            var all = buffer.ToArray();
            var text = Encoding.ASCII.GetString(all);
            var headerSection = text.Substring(0, (int)headerEnd);
            var lines = headerSection.Split("\r\n");
            var requestLine = lines[0].Split(' ');
            if (requestLine.Length < 2) return null;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
            }

            // Drain any request body (GET-with-body queries)
            if (headers.TryGetValue("Content-Length", out var lengthText) && int.TryParse(lengthText, out var length))
            {
                var expected = headerEnd + length;
                while (buffer.Length < expected)
                {
                    var read = await stream.ReadAsync(chunk, ct);
                    if (read == 0) break;
                    buffer.Write(chunk, 0, read);
                }
            }

            return (requestLine[0], requestLine[1], headers);
        }

        public void Dispose()
        {
            _cts?.Cancel();
            _listener?.Stop();
            _cts?.Dispose();
        }
    }
}
