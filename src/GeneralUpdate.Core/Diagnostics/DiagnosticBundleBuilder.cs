using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace GeneralUpdate.Core.Diagnostics;

/// <summary>
/// Builds a unified diagnostic bundle (schema 3) and persists it into the installation's
/// diagnostics directory as <c>{guid}.zip</c> plus <c>{guid}.meta.json</c>. A persisted
/// file is immutable: retries must upload the same bytes, and the uploader deletes both
/// files after the server confirms the upload.
/// </summary>
/// <remarks>
/// Bundle layout: <c>manifest.json</c> (schema, identity, failure context, file list),
/// <c>os-info.json</c>, <c>failure.json</c>, <c>event-log.json</c> (Windows only),
/// <c>trace.log</c> (tail excerpt of the current process's trace log). Every artifact
/// is size-capped and truncated with a marker; the machine name is deliberately omitted.
/// </remarks>
public static class DiagnosticBundleBuilder
{
    internal const int MaxEventLogEntries = 200;
    internal const int MaxEventLogMessageChars = 2048;
    internal const int MaxEventLogTotalChars = 1024 * 1024;
    internal const int MaxTraceBytes = 512 * 1024;
    internal const int MaxFailureJsonChars = 16 * 1024;
    internal const int MaxOsInfoChars = 8 * 1024;
    internal const long MaxBundleBytes = 19 * 1024 * 1024;
    private const string TruncatedMarker = "\n…(truncated)";

    /// <summary>
    /// Builds the bundle for one update failure. Never throws for collection problems —
    /// a missing artifact is simply left out of the manifest; a truly unusable bundle is
    /// removed and reported through <see cref="GeneralTracer"/>.
    /// </summary>
    /// <returns>The upload metadata; the bundle file path is <c>{directory}/{guid}.zip</c>.</returns>
    public static ArtifactUploadMetadata BuildBundle(string diagnosticsDirectory, string targetName, string version,
        int platform, DiagnosticFailureContext failure, TimeSpan eventLogWindow)
    {
        if (string.IsNullOrWhiteSpace(diagnosticsDirectory))
            throw new ArgumentException("A diagnostics directory is required.", nameof(diagnosticsDirectory));
        if (failure == null) throw new ArgumentNullException(nameof(failure));

        Directory.CreateDirectory(diagnosticsDirectory);
        var guid = Guid.NewGuid();
        var staging = Path.Combine(diagnosticsDirectory, "." + guid.ToString("N") + ".partial");
        var zipPath = Path.Combine(diagnosticsDirectory, guid.ToString("D") + ".zip");
        var metadata = new ArtifactUploadMetadata
        {
            Guid = guid.ToString("D"),
            Kind = "update",
            Schema = 3,
            Version = Truncate(version, 256),
            TargetName = Truncate(targetName, 256),
            Platform = platform,
            RecordId = failure.RecordId,
            RecordType = failure.RecordType,
        };

        var files = new List<string>();
        try
        {
            using (var zipStream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: false))
            {
                AddEntry(archive, "os-info.json", BuildOsInfo(MaxOsInfoChars), files);
                AddEntry(archive, "failure.json", BuildFailureJson(failure, MaxFailureJsonChars), files);
#if NET8_0_OR_GREATER
                // Event log is an optional section: a missing EventLog assembly, a stopped
                // event service or an ACL denial must not take down the whole bundle.
                try
                {
                    var eventLog = EventLogCollector.Collect(
                        DateTimeOffset.UtcNow - eventLogWindow, MaxEventLogEntries,
                        MaxEventLogMessageChars, MaxEventLogTotalChars);
                    if (eventLog != null) AddEntry(archive, "event-log.json", eventLog, files);
                }
                catch (Exception ex)
                {
                    GeneralTracer.Warn($"DiagnosticBundleBuilder: event-log section skipped — {ex.Message}");
                }
#endif
                var trace = ReadTraceExcerpt(MaxTraceBytes);
                if (trace != null) AddEntry(archive, "trace.log", trace, files);
                AddEntry(archive, "manifest.json", BuildManifestJson(guid, targetName, version, failure, files), files);
            }

            var bundleSize = new FileInfo(staging).Length;
            if (bundleSize > MaxBundleBytes)
                throw new InvalidDataException("The diagnostic bundle exceeds the upload size limit.");
            // Publish the metadata BEFORE the zip: a concurrent uploader only treats
            // "*.zip" files as work items and deletes one without metadata as an orphan —
            // so the zip must never become visible while its metadata is missing.
            WriteMetadataFile(diagnosticsDirectory, guid, metadata);
            File.Move(staging, zipPath);
            GeneralTracer.Info($"DiagnosticBundleBuilder: bundle {guid:D} written ({files.Count} artifacts).");
            return metadata;
        }
        catch
        {
            GeneralUpdate.Core.FileSystem.FileCleanup.TryDeleteFile(staging, "DiagnosticBundleBuilder");
            GeneralUpdate.Core.FileSystem.FileCleanup.TryDeleteFile(zipPath, "DiagnosticBundleBuilder");
            GeneralUpdate.Core.FileSystem.FileCleanup.TryDeleteFile(Path.Combine(diagnosticsDirectory, guid.ToString("D") + ".meta.json"), "DiagnosticBundleBuilder");
            throw;
        }
    }

    private static void AddEntry(ZipArchive archive, string name, string content, List<string> files)
    {
        if (string.IsNullOrEmpty(content)) return;
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
        files.Add(name);
    }

    private static string BuildOsInfo(int maxChars)
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteString("osDescription", RuntimeInformation.OSDescription);
            writer.WriteString("osArchitecture", RuntimeInformation.OSArchitecture.ToString());
            writer.WriteString("processArchitecture", RuntimeInformation.ProcessArchitecture.ToString());
            writer.WriteString("frameworkDescription", RuntimeInformation.FrameworkDescription);
            writer.WriteBoolean("is64BitProcess", Environment.Is64BitProcess);
            writer.WriteBoolean("is64BitOperatingSystem", Environment.Is64BitOperatingSystem);
            writer.WriteNumber("processorCount", Environment.ProcessorCount);
            writer.WriteString("capturedAtUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }
        return Truncate(Encoding.UTF8.GetString(output.ToArray()), maxChars);
    }

    private static string BuildFailureJson(DiagnosticFailureContext failure, int maxChars)
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            WriteFailure(writer, failure);
            writer.Flush();
        }
        return Truncate(Encoding.UTF8.GetString(output.ToArray()), maxChars);
    }

    private static void WriteFailure(Utf8JsonWriter writer, DiagnosticFailureContext failure)
    {
        writer.WriteStartObject();
        writer.WriteString("phase", failure.Phase);
        if (failure.Category.HasValue) writer.WriteNumber("category", failure.Category.Value);
        if (failure.RecordId.HasValue) writer.WriteNumber("recordId", failure.RecordId.Value);
        if (failure.RecordType.HasValue) writer.WriteNumber("recordType", failure.RecordType.Value);
        if (!string.IsNullOrEmpty(failure.AttemptId)) writer.WriteString("attemptId", failure.AttemptId);
        writer.WriteString("clientVersion", failure.ClientVersion);
        writer.WriteString("targetVersion", failure.TargetVersion);
        if (!string.IsNullOrEmpty(failure.ExceptionType)) writer.WriteString("exceptionType", failure.ExceptionType);
        // Sanitized: exception messages can embed download URLs (e.g. HttpRequestException
        // text) whose query strings carry signed-URL tokens — see SanitizeTrace.
        if (!string.IsNullOrEmpty(failure.Message)) writer.WriteString("message", SanitizeTrace(failure.Message));
        writer.WriteEndObject();
    }

    private static string BuildManifestJson(Guid guid, string targetName, string version,
        DiagnosticFailureContext failure, IReadOnlyList<string> files)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema", 3);
            writer.WriteString("guid", guid.ToString("D"));
            writer.WriteString("kind", "update");
            writer.WriteString("targetName", Truncate(targetName, 256));
            writer.WriteString("version", Truncate(version, 256));
            writer.WriteString("createdAtUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WritePropertyName("failure");
            WriteFailure(writer, failure);
            writer.WriteStartArray("files");
            foreach (var file in files) writer.WriteStringValue(file);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string ReadTraceExcerpt(int maxBytes)
    {
        try
        {
            var logDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
            if (!Directory.Exists(logDirectory)) return null;
            var today = "generalupdate-trace " + DateTime.Now.ToString("yyyy-MM-dd") + ".log";
            var path = Path.Combine(logDirectory, today);
            if (!File.Exists(path)) return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = stream.Length;
            var offset = Math.Max(0, length - maxBytes);
            stream.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var content = reader.ReadToEnd();
            content = SanitizeTrace(content);
            return offset > 0 ? Truncate(content, content.Length) : content;
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"DiagnosticBundleBuilder: failed to read the trace excerpt: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Redacts credential-bearing URL query strings from trace content: download URLs are
    /// logged in full by the download executor and signed-URL tokens must not leave the
    /// machine with a diagnostic bundle. Host and path are preserved for diagnosis.
    /// </summary>
    internal static string SanitizeTrace(string content)
    {
        if (string.IsNullOrEmpty(content)) return content;
        return System.Text.RegularExpressions.Regex.Replace(
            content,
            @"https?://[^\s""']+",
            match =>
            {
                var url = match.Value;
                var query = url.IndexOf('?');
                var fragment = url.IndexOf('#');
                var cut = fragment >= 0 && (query < 0 || fragment < query) ? fragment : query;
                return cut >= 0 ? url.Substring(0, cut) + "?REDACTED" : url;
            });
    }

    private static void WriteMetadataFile(string directory, Guid guid, ArtifactUploadMetadata metadata)
    {
        var path = Path.Combine(directory, guid.ToString("D") + ".meta.json");
        var json = JsonSerializer.Serialize(metadata, JsonContext.DiagnosticUploadMetadataJsonContext.Default.ArtifactUploadMetadata);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var bytes = Encoding.UTF8.GetBytes(json);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(true);
    }

    private static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxChars) return value ?? string.Empty;
        return value.Substring(0, maxChars) + TruncatedMarker;
    }
}
