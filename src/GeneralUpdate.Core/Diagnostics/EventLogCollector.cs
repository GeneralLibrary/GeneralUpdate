using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace GeneralUpdate.Core.Diagnostics;

/// <summary>
/// Collects recent error/warning entries from the Windows Application and System event
/// logs (Critical=1, Error=2, Warning=3). Informational entries are noise for this
/// purpose and are not collected. Windows-only; other platforms return null and the
/// bundle simply omits the artifact.
/// </summary>
#if NET8_0_OR_GREATER
public static class EventLogCollector
{
    /// <summary>
    /// Returns the collected entries as a JSON array, or null when nothing could be
    /// collected (non-Windows platform, no matching entries, or collection failure).
    /// Collection failures never throw — diagnostics must not affect the update flow.
    /// </summary>
    public static string? Collect(DateTimeOffset sinceUtc, int maxEntries, int maxMessageChars, int maxTotalChars)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var output = new MemoryStream();
            long totalChars = 0;
            var totalEntries = 0;
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartArray();
                foreach (var channel in new[] { "Application", "System" })
                {
                    var filter = $"*[System[(Level=1 or Level=2 or Level=3) and TimeCreated[@SystemTime >= '{sinceUtc.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}']]]";
                    var query = new System.Diagnostics.Eventing.Reader.EventLogQuery(
                        channel, System.Diagnostics.Eventing.Reader.PathType.LogName, filter)
                    {
                        ReverseDirection = true
                    };
                    using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(query);
                    while (reader.ReadEvent() is System.Diagnostics.Eventing.Reader.EventRecord record)
                    {
                        using (record)
                        {
                            var message = Truncate(TryFormatMessage(record), maxMessageChars);
                            writer.WriteStartObject();
                            writer.WriteString("time", record.TimeCreated?.ToUniversalTime()
                                .ToString("O", CultureInfo.InvariantCulture));
                            writer.WriteNumber("level", record.Level ?? 0);
                            writer.WriteString("channel", channel);
                            writer.WriteString("source", Truncate(record.ProviderName, 128));
                            writer.WriteNumber("eventId", record.Id);
                            writer.WriteString("message", message);
                            writer.WriteEndObject();
                            totalEntries++;
                            totalChars += message.Length + 128;
                        }
                        if (totalEntries >= maxEntries || totalChars >= maxTotalChars) break;
                    }
                    if (totalEntries >= maxEntries || totalChars >= maxTotalChars) break;
                }
                writer.WriteEndArray();
                writer.Flush();
            }
            return Encoding.UTF8.GetString(output.ToArray());
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"EventLogCollector: failed to collect event log entries: {ex.Message}");
            return null;
        }
    }

    private static string TryFormatMessage(System.Diagnostics.Eventing.Reader.EventRecord record)
    {
        try
        {
            return record.FormatDescription() ?? string.Empty;
        }
        catch
        {
            // The provider may be uninstalled or the event may be unreadable — the
            // metadata (time/source/id) is still worth keeping.
            return "<message unavailable>";
        }
    }

    private static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxChars) return value ?? string.Empty;
        return value.Substring(0, maxChars) + "\n…(truncated)";
    }
}
#endif
