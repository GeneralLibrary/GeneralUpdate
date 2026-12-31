using System.Text.Json;
using System.Text.Json.Serialization;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Diagnostics;
using GeneralUpdate.Core.Download.Models;
using GeneralUpdate.Core.Download.Reporting;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.JsonContext;

namespace CoreTest.JsonContext;

/// <summary>
///     Serialization smoke tests for every source-generated JSON context. These contexts
///     are the Native AOT / trimming surface: any DTO that is not wired into a context
///     throws at serialization time in an AOT build, so each one must round-trip with
///     reflection disabled.
/// </summary>
public class JsonContextSmokeTests
{
    [Fact]
    public void ProcessContract_round_trips()
    {
        // ProcessContract validates that the installation path exists — use a real one.
        var installPath = Path.Combine(Path.GetTempPath(), "jsonctx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(installPath);
        try
        {
            var contract = ConfigurationMapper.MapToProcessContract(new UpdateContext
            {
                MainAppName = "App.exe",
                InstallPath = installPath,
                ClientVersion = "1.0.0",
                LastVersion = "2.0.0",
                AppSecretKey = "key",
                Encoding = System.Text.Encoding.UTF8,
                BackupDirectory = Path.Combine(installPath, ".backups", "backup-x"),
                TempPath = Path.Combine(Path.GetTempPath(), "jsonctx-temp-" + Guid.NewGuid().ToString("N"))
            }, new List<VersionEntry> { new() { Name = "p.zip", Version = "2.0.0", AppType = 1 } },
                BlackDefaults.DefaultFormats, BlackDefaults.DefaultFiles, BlackDefaults.DefaultDirectories);

            var json = JsonSerializer.Serialize(contract, ProcessContractJsonContext.Default.ProcessContract);
            var restored = JsonSerializer.Deserialize(json, ProcessContractJsonContext.Default.ProcessContract);

            Assert.NotNull(restored);
            Assert.Equal("App.exe", restored!.AppName);
            Assert.Equal(installPath, restored.InstallPath);
            Assert.Equal("2.0.0", restored.LastVersion);
            Assert.Single(restored.UpdateVersions);
        }
        finally
        {
            try { Directory.Delete(installPath); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void VersionResp_round_trips()
    {
        var response = new VersionRespDTO
        {
            Code = 200,
            Body = new List<VersionEntry>
            {
                new() { RecordId = 7, Name = "a.zip", Version = "2.0.0", Hash = "AB12", AppType = (int)AppType.Client }
            }
        };

        var json = JsonSerializer.Serialize(response, VersionRespJsonContext.Default.VersionRespDTO);
        var restored = JsonSerializer.Deserialize(json, VersionRespJsonContext.Default.VersionRespDTO);

        Assert.NotNull(restored);
        Assert.Equal(200, restored!.Code);
        var entry = Assert.Single(restored.Body!);
        Assert.Equal("a.zip", entry.Name);
        Assert.Equal(7, entry.RecordId);
    }

    [Fact]
    public void UpdateReport_and_ReportResp_round_trip()
    {
        var report = new UpdateReport(42, (int)UpdateStatus.Failure, 1)
        {
            EventId = Guid.NewGuid(),
            Sequence = 3,
            Category = (int)FailureCategory.Download
        };
        var json = JsonSerializer.Serialize(report, UpdateReportJsonContext.Default.UpdateReport);
        var restored = JsonSerializer.Deserialize(json, UpdateReportJsonContext.Default.UpdateReport);
        Assert.NotNull(restored);
        Assert.Equal(42, restored!.RecordId);
        Assert.Equal((int)UpdateStatus.Failure, restored.Status);
        Assert.Equal(3, restored.Sequence);

        var resp = new BaseResponseDTO<bool> { Code = 200, Body = true };
        var respJson = JsonSerializer.Serialize(resp, ReportRespJsonContext.Default.BaseResponseDTOBoolean);
        var restoredResp = JsonSerializer.Deserialize(respJson, ReportRespJsonContext.Default.BaseResponseDTOBoolean);
        Assert.NotNull(restoredResp);
        Assert.True(restoredResp!.Body);
    }

    [Fact]
    public void HttpParameter_dictionary_round_trips()
    {
        var payload = new Dictionary<string, object>
        {
            ["version"] = "1.0.0",
            ["appType"] = 1,
            ["appKey"] = "secret"
        };
        var json = JsonSerializer.Serialize(payload, HttpParameterJsonContext.Default.DictionaryStringObject);
        Assert.Contains("\"version\":\"1.0.0\"", json);
        Assert.Contains("\"appType\":1", json);
        Assert.Contains("\"appKey\":\"secret\"", json);
    }

    [Fact]
    public void PushPayload_round_trips()
    {
        var payload = new PushPayload
        {
            RecordId = 9,
            Version = "3.0.0",
            Url = "https://example.test/push.zip",
            Hash = "FF01"
        };
        var json = JsonSerializer.Serialize(payload, PushPayloadJsonContext.Default.PushPayload);
        var restored = JsonSerializer.Deserialize(json, PushPayloadJsonContext.Default.PushPayload);
        Assert.NotNull(restored);
        Assert.Equal("3.0.0", restored!.Version);
        Assert.Equal(9, restored.RecordId);
    }

    [Fact]
    public void FileNodes_round_trip()
    {
        var nodes = new List<FileNode> { new() { Path = "a/b.txt", Hash = "HASH" } };
        var json = JsonSerializer.Serialize(nodes, FileNodesJsonContext.Default.ListFileNode);
        var restored = JsonSerializer.Deserialize(json, FileNodesJsonContext.Default.ListFileNode);
        Assert.NotNull(restored);
        Assert.Single(restored!);
        Assert.Equal("a/b.txt", restored[0].Path);
    }

    [Fact]
    public void ArtifactUploadMetadata_round_trips()
    {
        var metadata = new ArtifactUploadMetadata
        {
            Guid = "bundle-1",
            Kind = "diagnostic",
            Schema = 3,
            Version = "1.0.0",
            TargetName = "App.exe"
        };
        var json = JsonSerializer.Serialize(metadata, DiagnosticUploadMetadataJsonContext.Default.ArtifactUploadMetadata);
        var restored = JsonSerializer.Deserialize(json, DiagnosticUploadMetadataJsonContext.Default.ArtifactUploadMetadata);
        Assert.NotNull(restored);
        Assert.Equal("diagnostic", restored!.Kind);
        Assert.Equal(3, restored.Schema);
    }

    [Fact]
    public void UpdateRequestConfig_round_trips()
    {
        var config = new UpdateRequest { UpdateUrl = "https://example.test/update", AppSecretKey = "key" };
        var json = JsonSerializer.Serialize(config, UpdateRequestConfigJsonContext.Default.UpdateRequest);
        var restored = JsonSerializer.Deserialize(json, UpdateRequestConfigJsonContext.Default.UpdateRequest);
        Assert.NotNull(restored);
        Assert.Equal("https://example.test/update", restored!.UpdateUrl);
    }
}
