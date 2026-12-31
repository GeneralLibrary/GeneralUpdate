using System.Collections.Generic;
using System.Text.Json;

using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Download.Models;
using GeneralUpdate.Core.JsonContext;
using GeneralUpdate.Core.Strategy;

using Xunit;

namespace CoreTest.Configuration;

/// <summary>
///     Contract tests for the server-issued diagnostic upload contract:
///     the version-check response carries <c>diagnosticUploadUrl</c> and
///     <c>diagnosticUploadHeaders</c> (camelCase, matching the GeneralSpace
///     server), <see cref="VersionEntry"/> parses them, and
///     <see cref="ClientStrategy.ApplyServerDiagnosticContract" /> mirrors them
///     into the configuration so both the host and the upgrade process (via the
///     IPC contract) can upload diagnostic bundles.
/// </summary>
public class ServerDiagnosticContractTests
{
    private const string ResponseJson = """
        {
            "code": 200,
            "message": "Request succeeded.",
            "body": [
                {
                    "recordId": 11,
                    "name": "chain-2.1.0",
                    "hash": "abc",
                    "url": "http://host/File/Download/abc",
                    "version": "2.1.0",
                    "appType": 0,
                    "packageType": 1,
                    "diagnosticUploadUrl": "http://host/Fault/UploadArtifact",
                    "diagnosticUploadHeaders": { "X-Tenant-Id": "tenant-1" }
                },
                {
                    "recordId": 11,
                    "name": "full-2.0.0",
                    "hash": "def",
                    "url": "http://host/File/Download/def",
                    "version": "2.0.0",
                    "appType": 0,
                    "packageType": 2,
                    "diagnosticUploadUrl": "http://host/Fault/UploadArtifact",
                    "diagnosticUploadHeaders": { "X-Tenant-Id": "tenant-1" }
                }
            ]
        }
        """;

    [Fact]
    public void VersionRespDTO_ParsesServerDiagnosticContract()
    {
        var resp = JsonSerializer.Deserialize(ResponseJson, VersionRespJsonContext.Default.VersionRespDTO);

        Assert.NotNull(resp);
        Assert.Equal(200, resp!.Code);
        Assert.NotNull(resp.Body);
        Assert.All(resp.Body, entry =>
        {
            Assert.Equal("http://host/Fault/UploadArtifact", entry.DiagnosticUploadUrl);
            Assert.NotNull(entry.DiagnosticUploadHeaders);
            Assert.Equal("tenant-1", entry.DiagnosticUploadHeaders!["X-Tenant-Id"]);
        });
    }

    [Fact]
    public void VersionRespDTO_MissingContractFields_LeavesEntriesNull()
    {
        const string json = """
            {
                "code": 200,
                "message": "Request succeeded.",
                "body": [
                    { "recordId": 12, "name": "n", "hash": "h", "url": "http://host/File/Download/h", "version": "2.1.0", "packageType": 1 }
                ]
            }
            """;

        var resp = JsonSerializer.Deserialize(json, VersionRespJsonContext.Default.VersionRespDTO);

        Assert.NotNull(resp);
        var entry = Assert.Single(resp!.Body);
        Assert.Null(entry.DiagnosticUploadUrl);
        Assert.Null(entry.DiagnosticUploadHeaders);
    }

    private static List<DownloadAsset> AssetsWith(VersionEntry entry) =>
        new() { new DownloadAsset("n", "http://host/f", 1, null, "2.1.0", VersionContext: entry) };

    [Fact]
    public void ApplyServerDiagnosticContract_FillsConfigFromEntries()
    {
        var config = new UpdateRequest { DiagnosticUploadEnabled = true };
        var entry = new VersionEntry
        {
            DiagnosticUploadUrl = "http://host/Fault/UploadArtifact",
            DiagnosticUploadHeaders = new Dictionary<string, string> { ["X-Tenant-Id"] = "tenant-1" }
        };

        ClientStrategy.ApplyServerDiagnosticContract(config, AssetsWith(entry));

        Assert.Equal("http://host/Fault/UploadArtifact", config.DiagnosticUploadUrl);
        Assert.NotNull(config.DiagnosticUploadHeaders);
        Assert.Equal("tenant-1", config.DiagnosticUploadHeaders!["X-Tenant-Id"]);
    }

    [Fact]
    public void ApplyServerDiagnosticContract_HostProvidedValueWins()
    {
        var config = new UpdateRequest
        {
            DiagnosticUploadEnabled = true,
            DiagnosticUploadUrl = "http://custom/upload",
            DiagnosticUploadHeaders = new Dictionary<string, string> { ["X-Custom"] = "v" }
        };
        var entry = new VersionEntry
        {
            DiagnosticUploadUrl = "http://host/Fault/UploadArtifact",
            DiagnosticUploadHeaders = new Dictionary<string, string> { ["X-Tenant-Id"] = "tenant-1" }
        };

        ClientStrategy.ApplyServerDiagnosticContract(config, AssetsWith(entry));

        Assert.Equal("http://custom/upload", config.DiagnosticUploadUrl);
        Assert.NotNull(config.DiagnosticUploadHeaders);
        Assert.Equal("v", config.DiagnosticUploadHeaders!["X-Custom"]);
    }

    [Fact]
    public void ApplyServerDiagnosticContract_NoServerContract_KeepsConfigUntouched()
    {
        var config = new UpdateRequest { DiagnosticUploadEnabled = true };
        var entry = new VersionEntry { Version = "2.1.0" };

        ClientStrategy.ApplyServerDiagnosticContract(config, AssetsWith(entry));

        Assert.Null(config.DiagnosticUploadUrl);
        Assert.Null(config.DiagnosticUploadHeaders);
    }

    [Fact]
    public void ApplyServerDiagnosticContract_NonVersionEntryContext_Skips()
    {
        var config = new UpdateRequest { DiagnosticUploadEnabled = true };
        var assets = new List<DownloadAsset>
        {
            new("n", "http://host/f", 1, null, "2.1.0", VersionContext: null)
        };

        ClientStrategy.ApplyServerDiagnosticContract(config, assets);

        Assert.Null(config.DiagnosticUploadUrl);
        Assert.Null(config.DiagnosticUploadHeaders);
    }
}
