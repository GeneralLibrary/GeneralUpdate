using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Extension.Catalog;
using GeneralUpdate.Extension.Compatibility;
using GeneralUpdate.Extension.Common.DTOs;
using GeneralUpdate.Extension.Common.Enums;
using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Communication;
using GeneralUpdate.Extension.Core;
using GeneralUpdate.Extension.Dependencies;
using GeneralUpdate.Extension.Download;
using GeneralUpdate.Extension.Utilities;
using Newtonsoft.Json;
using Xunit;

namespace ExtensionNet48SmokeTest;

/// <summary>
/// Smoke tests running the netstandard2.0 library on the .NET Framework 4.8 runtime.
/// These validate cross-target behavior that net10-based tests cannot see: HttpClientHandler
/// on the framework stack, Trace/File IO behavior, SHA256/RSA availability and ZipFile usage.
/// </summary>
public class Net48SmokeTests : IDisposable
{
    private readonly string _dir;

    public Net48SmokeTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ExtNet48_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Semver_解析与比较在Framework上正常()
    {
        Assert.True(Semver.TryParse("1.2.3-beta.1", out var v));
        Assert.Equal(1, v.Major);
        Assert.True(Semver.Compare("1.2.3", "1.2.2") > 0);
        Assert.True(Semver.Compare("1.0.0-alpha", "1.0.0") < 0);
    }

    [Fact]
    public void VersionRange_满足判定在Framework上正常()
    {
        Assert.True(DependencyRef.TryParse("dep@^1.2.3", out var reference));
        Assert.True(reference.Range.IsSatisfiedBy("1.9.0"));
        Assert.False(reference.Range.IsSatisfiedBy("2.0.0"));
    }

    [Fact]
    public void Sha256与Rsa在Framework上可用于包校验()
    {
        var file = Path.Combine(_dir, "pkg.bin");
        File.WriteAllBytes(file, new byte[] { 9, 8, 7, 6 });

        using var rsa = RSA.Create(2048);
        var parameters = rsa.ExportParameters(false);
        var publicKeyXml = "<RSAKeyValue><Modulus>" + Convert.ToBase64String(parameters.Modulus) +
                           "</Modulus><Exponent>" + Convert.ToBase64String(parameters.Exponent) +
                           "</Exponent></RSAKeyValue>";

        var signature = PackageSignatureVerifier.Sign(file, rsa);
        Assert.True(PackageSignatureVerifier.Verify(file, signature, publicKeyXml, out var error));
    }

    [Fact]
    public void 本地安装_进catalog_重启可见()
    {
        var zipPath = Path.Combine(_dir, "smoke-ext_1.0.0.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("payload.txt");
            using (var writer = new StreamWriter(entry.Open()))
                writer.Write("fw-payload");

            var manifest = archive.CreateEntry("manifest.json");
            using (var writer = new StreamWriter(manifest.Open()))
                writer.Write(JsonConvert.SerializeObject(
                    new ExtensionMetadata { Id = "smoke-id", Name = "smoke-ext", Version = "1.0.0" }));
        }

        var host = new GeneralExtensionHost(new ExtensionHostOptions
        {
            HostVersion = "1.0.0",
            ExtensionsDirectory = _dir,
            ServerUrl = "https://127.0.0.1:1" // never contacted in this test
        });

        Assert.True(host.InstallFromLocalAsync(zipPath).GetAwaiter().GetResult());
        Assert.NotNull(host.ExtensionCatalog.GetInstalledExtensionById("smoke-id"));
        Assert.Equal("fw-payload", File.ReadAllText(Path.Combine(_dir, "smoke-ext", "payload.txt")));

        // Restart resilience through a fresh catalog instance.
        var fresh = new ExtensionCatalog(_dir);
        fresh.LoadInstalledExtensions();
        Assert.Equal("1.0.0", fresh.GetInstalledExtensionById("smoke-id").Version);
    }

    [Fact]
    public void ZipSlip_整体拒绝()
    {
        var evilZip = Path.Combine(_dir, "evil.zip");
        using (var archive = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("..\\evil.txt");
            using (var writer = new StreamWriter(entry.Open()))
                writer.Write("evil");
        }

        var host = new GeneralExtensionHost(new ExtensionHostOptions
        {
            HostVersion = "1.0.0",
            ExtensionsDirectory = _dir,
            ServerUrl = "https://127.0.0.1:1"
        });

        Assert.False(host.InstallFromLocalAsync(evilZip).GetAwaiter().GetResult());
        Assert.False(File.Exists(Path.Combine(_dir, "evil.txt")));
    }

    [Fact]
    public async Task 真实HTTP下载_断点续传与更新()
    {
        using var server = new FakeServer();
        server.Start();

        var payload = new byte[48 * 1024];
        new Random(7).NextBytes(payload);
        server.RegisterDownload("fw-id", payload);

        using (var serverExtensionsFile = new MemoryStream())
        {
            var json = JsonConvert.SerializeObject(new
            {
                Code = "",
                Message = "",
                Body = new
                {
                    Items = new[]
                    {
                        new ExtensionDTO
                        {
                            Id = "fw-id", Name = "fw-ext", Version = "1.0.0", Format = ".zip",
                            SupportedPlatforms = TargetPlatform.All, Status = true
                        }
                    },
                    TotalCount = 1
                }
            });
            var bytes = Encoding.UTF8.GetBytes(json);
            serverExtensionsFile.Write(bytes, 0, bytes.Length);
            server.RegisterQuery(serverExtensionsFile.ToArray());
        }

        // Legacy constructor — exactly the production path a .NET Framework app takes.
        var host = new GeneralExtensionHost(new ExtensionHostOptions
        {
            HostVersion = "1.0.0",
            ExtensionsDirectory = _dir,
            ServerUrl = server.BaseUrl,
            UseSystemProxy = false, // ignore any system proxy on this machine for 127.0.0.1
            DownloadRetryAttempts = 2
        });

        // Resume download over real sockets.
        var savePath = Path.Combine(_dir, "fw.zip");
        using (var fs = new FileStream(savePath, FileMode.Create, FileAccess.Write))
        {
            fs.Write(payload, 0, payload.Length / 2); // half-file partial
        }

        Assert.True(await host.DownloadExtensionAsync("fw-id", savePath));
        using (var fs = File.OpenRead(savePath))
        {
            Assert.Equal(payload.Length, fs.Length);
            var first = payload[0];
            Assert.Equal(first, (byte)fs.ReadByte());
        }

        // CheckForUpdates against a real HTTP query endpoint; this validates the query
        // transport path on the framework stack. CheckForUpdates compares per installed
        // extension, so "fw-id" is registered as installed at 0.9.0 first: the server's 1.0.0
        // then comes back as the update entry, proving the query transport returned the item
        // (an empty result cannot mean "the query returned an error with no body").
        host.ExtensionCatalog.AddOrUpdateInstalledExtension(
            new ExtensionMetadata { Id = "fw-id", Name = "fw-ext", Version = "0.9.0" });
        var updates = await host.CheckForUpdatesAsync();
        Assert.Single(updates);
        Assert.Equal("fw-id", updates[0].ExtensionId);
        Assert.Equal("1.0.0", updates[0].AvailableVersion);
        Assert.Equal("0.9.0", updates[0].InstalledVersion);
    }

    /// <summary>
    /// Minimal HTTP/1.1 server over TcpListener (loopback, random port).
    /// </summary>
    private sealed class FakeServer : IDisposable
    {
        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private byte[] _queryResponse = Encoding.UTF8.GetBytes("{\"Code\":\"\",\"Body\":{\"Items\":[],\"TotalCount\":0}}");
        private readonly Dictionary<string, byte[]> _downloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        public string BaseUrl { get; private set; }

        public void RegisterQuery(byte[] response) => _queryResponse = response;

        public void RegisterDownload(string id, byte[] content) => _downloads[id] = content;

        public void Start()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = "http://127.0.0.1:" + port;
            _cts = new CancellationTokenSource();
            Task.Run((Action)AcceptLoop, _cts.Token);
        }

        private void AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = _listener.AcceptTcpClient(); }
                catch { break; }

                Task.Run(() => Handle(client), _cts.Token);
            }
        }

        private void Handle(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            {
                try
                {
                    var header = ReadHeaders(stream);
                    if (header == null) return;

                    byte[] body;
                    var extra = new List<string>();

                    if (header.Path.StartsWith("/Query", StringComparison.Ordinal))
                    {
                        body = _queryResponse;
                    }
                    else if (header.Path.StartsWith("/Download/", StringComparison.Ordinal))
                    {
                        var id = header.Path.Substring(10);
                        if (!_downloads.TryGetValue(id, out var content))
                        {
                            body = Encoding.ASCII.GetBytes("not found");
                            WriteResponse(stream, "404 Not Found", "text/plain", body, extra);
                            return;
                        }

                        string range;
                        if (header.Headers.TryGetValue("Range", out range) && range.StartsWith("bytes=", StringComparison.Ordinal))
                        {
                            var startText = range.Substring(6).TrimEnd('-');
                            long start;
                            if (long.TryParse(startText, out start) && start > 0 && start < content.Length)
                            {
                                var remaining = new byte[content.Length - start];
                                Array.Copy(content, start, remaining, 0, remaining.Length);
                                extra.Add("Content-Range: bytes " + start + "-" + (content.Length - 1) + "/" + content.Length);
                                WriteResponse(stream, "206 Partial Content", "application/octet-stream", remaining, extra);
                                return;
                            }

                            extra.Add("Content-Range: bytes */" + content.Length);
                            WriteResponse(stream, "416 Requested Range Not Satisfiable", "text/plain", new byte[0], extra);
                            return;
                        }

                        body = content;
                    }
                    else
                    {
                        body = Encoding.ASCII.GetBytes("not found");
                        WriteResponse(stream, "404 Not Found", "text/plain", body, extra);
                        return;
                    }

                    WriteResponse(stream, "200 OK", "application/json", body, extra);
                }
                catch
                {
                    // smoke server — ignore per-connection failures
                }
            }
        }

        private static void WriteResponse(NetworkStream stream, string status, string contentType, byte[] body, List<string> extraHeaders)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append("\r\n");
            sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            foreach (var header in extraHeaders) sb.Append(header).Append("\r\n");
            sb.Append("Connection: close\r\n\r\n");

            var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static RequestInfo ReadHeaders(NetworkStream stream)
        {
            var buffer = new MemoryStream();
            var chunk = new byte[4096];

            while (true)
            {
                var read = stream.Read(chunk, 0, chunk.Length);
                if (read == 0) return null;
                buffer.Write(chunk, 0, read);

                var text = Encoding.ASCII.GetString(buffer.ToArray());
                var idx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (idx >= 0)
                {
                    var headerSection = text.Substring(0, idx + 4);
                    var lines = headerSection.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    var requestLine = lines[0].Split(' ');
                    if (requestLine.Length < 2) return null;

                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 1; i < lines.Length; i++)
                    {
                        var colon = lines[i].IndexOf(':');
                        if (colon > 0) headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                    }

                    return new RequestInfo { Path = requestLine[1], Headers = headers };
                }

                if (buffer.Length > 64 * 1024) return null;
            }
        }

        private sealed class RequestInfo
        {
            public string Path;
            public Dictionary<string, string> Headers;
        }

        public void Dispose()
        {
            if (_cts != null) _cts.Cancel();
            if (_listener != null) _listener.Stop();
            if (_cts != null) _cts.Dispose();
        }
    }
}
