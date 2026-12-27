using System.Text.Json;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.JsonContext;

namespace CoreTest.Configuration;

/// <summary>
///     The OSS channel configuration records had no coverage at all; these round-trips
///     double as AOT serialization smoke tests for their source-generated JSON contexts.
/// </summary>
public class OssConfigurationTests
{
    [Fact]
    public void OssConfiguration_round_trips_through_its_source_generated_context()
    {
        var configuration = new OssConfiguration("https://oss.example.test/app", "Update.exe",
            "1.2.3", "versions.json");

        var json = JsonSerializer.Serialize(configuration, OssConfigurationJsonContext.Default.OssConfiguration);
        var restored = JsonSerializer.Deserialize(json, OssConfigurationJsonContext.Default.OssConfiguration);

        Assert.NotNull(restored);
        Assert.Equal(configuration.Url, restored!.Url);
        Assert.Equal(configuration.UpdateAppName, restored.UpdateAppName);
        Assert.Equal(configuration.CurrentVersion, restored.CurrentVersion);
        Assert.Equal("versions.json", restored.VersionFileName);
    }

    [Fact]
    public void OssVersionRecord_round_trips_through_its_source_generated_context()
    {
        var record = new OssVersionRecord
        {
            PubTime = new DateTime(2026, 12, 27, 10, 30, 0, DateTimeKind.Utc),
            PacketName = "app-2.0.0.zip",
            Hash = "abc123",
            Version = "2.0.0",
            Url = "https://oss.example.test/app-2.0.0.zip",
            Format = "zip",
            Password = "secret"
        };

        var json = JsonSerializer.Serialize(record, OssVersionRecordJsonContext.Default.OssVersionRecord);
        var restored = JsonSerializer.Deserialize(json, OssVersionRecordJsonContext.Default.OssVersionRecord);

        Assert.NotNull(restored);
        Assert.Equal(record.PacketName, restored!.PacketName);
        Assert.Equal("2.0.0", restored.Version);
        Assert.Equal("abc123", restored.Hash);
        Assert.Equal(record.Url, restored.Url);
        Assert.Equal("zip", restored.Format);
        Assert.Equal("secret", restored.Password);
    }
}
