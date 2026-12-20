using System.IO.Compression;
using GeneralUpdate.Core.Diagnostics;
using GeneralUpdate.Core.Download.Reporting;
using GeneralUpdate.Core.FileSystem;

namespace CoreTest.Diagnostics;

public class DiagnosticBundleBuilderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "diag-bundle-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void BuildBundle_writes_zip_and_metadata_with_schema3_manifest()
    {
        var stateRoot = UpdateStateDirectory.ForInstall(_root);
        var diagnostics = UpdateStateDirectory.DiagnosticsDirectory(stateRoot);
        var failure = new DiagnosticFailureContext
        {
            Phase = "Extract",
            Category = (int)FailureCategory.Extract,
            RecordId = 303,
            RecordType = 1,
            AttemptId = Guid.NewGuid().ToString("D"),
            ClientVersion = "1.0.0",
            TargetVersion = "2.0.0",
            ExceptionType = "InvalidDataException",
            Message = "Extract failed.",
        };

        var metadata = DiagnosticBundleBuilder.BuildBundle(
            diagnostics, "MyApp", "2.0.0", platform: 0, failure, TimeSpan.FromHours(24));

        Assert.Equal("update", metadata.Kind);
        Assert.Equal(3, metadata.Schema);
        Assert.Equal(303, metadata.RecordId);
        Assert.Equal(1, metadata.RecordType);

        var zipPath = Path.Combine(diagnostics, metadata.Guid + ".zip");
        var metaPath = Path.Combine(diagnostics, metadata.Guid + ".meta.json");
        Assert.True(File.Exists(zipPath), $"Missing {zipPath}");
        Assert.True(File.Exists(metaPath), "Missing metadata file");

        using var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var names = archive.Entries.Select(e => e.FullName).ToHashSet();
        Assert.Contains("manifest.json", names);
        Assert.Contains("os-info.json", names);
        Assert.Contains("failure.json", names);
        Assert.Contains("trace.log", names);
        if (!OperatingSystem.IsWindows())
            Assert.DoesNotContain("event-log.json", names);

        var manifest = ReadEntry(archive, "manifest.json");
        Assert.Contains("\"schema\": 3", manifest);
        Assert.Contains("\"kind\": \"update\"", manifest);
        Assert.Contains("\"phase\": \"Extract\"", manifest);
        Assert.Contains("os-info.json", manifest);
        var failureJson = ReadEntry(archive, "failure.json");
        Assert.Contains("\"recordId\":303", failureJson);
        Assert.Contains("\"exceptionType\":\"InvalidDataException\"", failureJson);
        var osInfo = ReadEntry(archive, "os-info.json");
        Assert.Contains("osDescription", osInfo);
        Assert.DoesNotContain("machineName", osInfo, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildBundle_collects_a_fresh_guid_per_failure()
    {
        var diagnostics = UpdateStateDirectory.DiagnosticsDirectory(UpdateStateDirectory.ForInstall(_root));
        var failure = new DiagnosticFailureContext { Phase = "Download", ClientVersion = "1.0.0" };

        var first = DiagnosticBundleBuilder.BuildBundle(diagnostics, "MyApp", "2.0.0", 0, failure, TimeSpan.FromHours(24));
        var second = DiagnosticBundleBuilder.BuildBundle(diagnostics, "MyApp", "2.0.0", 0, failure, TimeSpan.FromHours(24));

        Assert.NotEqual(first.Guid, second.Guid);
        Assert.True(File.Exists(Path.Combine(diagnostics, first.Guid + ".zip")));
        Assert.True(File.Exists(Path.Combine(diagnostics, second.Guid + ".zip")));
    }

    [Fact]
    public void SanitizeTrace_redacts_query_and_fragment_but_keeps_host_and_path()
    {
        const string signed = "https://bucket.example.com/app.zip?X-Amz-Signature=secret&Expires=1";
        const string fragment = "https://ops.example.com/status#token=secret";
        const string plain = "https://ops.example.com/health";
        var sanitized = DiagnosticBundleBuilder.SanitizeTrace($"{signed} {fragment} {plain}");

        Assert.DoesNotContain("secret", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("https://bucket.example.com/app.zip?REDACTED", sanitized);
        Assert.Contains("https://ops.example.com/status?REDACTED", sanitized);
        Assert.Contains(plain, sanitized);
    }

    [Fact]
    public void BuildBundle_redacts_signed_urls_from_failure_messages()
    {
        var diagnostics = UpdateStateDirectory.DiagnosticsDirectory(UpdateStateDirectory.ForInstall(_root));
        const string secret = "Signature=tokENSECRET123&Expires=9999999999";
        var failure = new DiagnosticFailureContext
        {
            Phase = "Download",
            ClientVersion = "1.0.0",
            Message = $"Server responded 416 RequestedRangeNotSatisfiable for 'https://bucket.example.com/app.zip?{secret}'.",
        };

        var metadata = DiagnosticBundleBuilder.BuildBundle(
            diagnostics, "MyApp", "2.0.0", platform: 0, failure, TimeSpan.FromHours(24));

        using var stream = new FileStream(Path.Combine(diagnostics, metadata.Guid + ".zip"), FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var failureJson = ReadEntry(archive, "failure.json");
        var manifest = ReadEntry(archive, "manifest.json");
        Assert.DoesNotContain(secret, failureJson);
        Assert.DoesNotContain(secret, manifest);
        Assert.Contains("https://bucket.example.com/app.zip?REDACTED", failureJson);
        Assert.Contains("https://bucket.example.com/app.zip?REDACTED", manifest);
    }

    private static string ReadEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name) ?? throw new InvalidOperationException($"Missing entry {name}");
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
