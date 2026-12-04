using System.Globalization;
using System.Runtime.Versioning;
using GeneralUpdate.Drivelution.Abstractions.Models;

namespace GeneralUpdate.Drivelution.Windows.Helpers;

/// <summary>
/// PnPUtil output parsing helpers.
/// pnputil output is localized (labels differ between e.g. en-US and zh-CN Windows), so labels
/// are matched against a small alias table; unrecognized lines are ignored gracefully.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class PnpUtilHelper
{
    // Label aliases for pnputil /enum-drivers and /enum-devices (en-US, zh-CN).
    private static readonly Dictionary<string, string[]> FieldAliases = new(StringComparer.Ordinal)
    {
        ["PublishedName"] = ["Published Name", "发布名称"],
        ["OriginalName"] = ["Original Name", "原始名称"],
        ["Provider"] = ["Provider Name", "提供程序名称", "提供者名称"],
        ["ClassName"] = ["Class Name", "类名称", "类名"],
        ["ClassGuid"] = ["Class GUID", "类 GUID"],
        ["Version"] = ["Driver Version", "驱动程序版本", "驱动版本"],
        ["SignerName"] = ["Signer Name", "签名者", "签名者名称"],
        ["FilePath"] = ["File Path", "文件路径"],
        ["Date"] = ["Date", "日期"],
        ["InstanceId"] = ["Instance ID", "实例 ID", "实例标识符"],
        ["Description"] = ["Device Description", "设备描述"],
        ["Status"] = ["Status", "状态"],
        ["ProblemCode"] = ["Problem Code", "问题代码"],
        ["DriverName"] = ["Driver Name", "驱动程序名称", "驱动名称"],
        ["HardwareIds"] = ["Hardware ID", "硬件 ID", "硬件标识"]
    };

    /// <summary>
    /// Exit code reported by pnputil when an operation succeeded but requires a reboot
    /// (ERROR_SUCCESS_REBOOT_REQUIRED).
    /// </summary>
    public const int ExitCodeRebootRequired = 3010;

    /// <summary>
    /// Marker substrings (en-US / zh-CN) indicating a restart is required, found in pnputil output.
    /// </summary>
    private static readonly string[] RestartMarkers =
    [
        "restart your computer",
        "restart the computer",
        "must be restarted",
        "重新启动计算机",
        "重新启动电脑",
        "重启计算机",
        "重启电脑"
    ];

    /// <summary>
    /// Parses `pnputil /enum-drivers` output into installed-driver entries.
    /// Win11 renders the "Driver Version" field as "&lt;date&gt; &lt;version&gt;" in one line
    /// (e.g. "03/19/2019 1.0.0.8656"); older builds may provide a separate "Date" line — both
    /// shapes are handled.
    /// </summary>
    public static List<InstalledDriverInfo> ParseEnumDrivers(string output)
    {
        var drivers = new List<InstalledDriverInfo>();

        foreach (var block in SplitBlocks(output))
        {
            var fields = ParseBlock(block);

            var publishedName = Get(fields, "PublishedName");
            var originalName = Get(fields, "OriginalName");

            // Locale fallback: on Windows locales outside the alias table the labels do not
            // match, so derive the block positionally. pnputil driver blocks always start with
            // the published name (oemXX.inf) followed by the original name.
            if (string.IsNullOrEmpty(publishedName) && string.IsNullOrEmpty(originalName))
            {
                (publishedName, originalName) = ParseDriverBlockPositional(block);
                if (string.IsNullOrEmpty(publishedName) && string.IsNullOrEmpty(originalName))
                    continue; // not a driver block
            }

            // "Driver Version" is "<date> <version>" on Win11; split the trailing dot-separated
            // token off as the version and keep the rest as the date.
            var (version, dateFromVersion) = SplitDriverVersion(Get(fields, "Version"));

            if (string.IsNullOrEmpty(version))
            {
                // Locale fallback: scan the whole block for a dot-separated numeric version token.
                version = ExtractVersionPositional(block);
            }

            var explicitDate = TryParseDate(Get(fields, "Date")) ?? dateFromVersion;

            drivers.Add(new InstalledDriverInfo
            {
                PublishedName = publishedName,
                Name = string.IsNullOrEmpty(originalName)
                    ? Path.GetFileNameWithoutExtension(publishedName)
                    : Path.GetFileNameWithoutExtension(originalName),
                Provider = Get(fields, "Provider"),
                Version = version,
                ClassName = Get(fields, "ClassName"),
                SignerName = Get(fields, "SignerName"),
                FilePath = Get(fields, "FilePath"),
                RawDate = Get(fields, "Date") is { Length: > 0 } raw ? raw : dateFromVersion?.ToString("yyyy-MM-dd") ?? string.Empty,
                Date = explicitDate
            });
        }

        return drivers;
    }

    /// <summary>
    /// Parses `pnputil /enum-devices [/connected]` output. Returns entries with the fields that
    /// were present; missing fields stay empty (output shape varies across Windows versions).
    /// </summary>
    public static List<InstalledDriverInfo> ParseEnumDevices(string output)
    {
        var devices = new List<InstalledDriverInfo>();

        foreach (var block in SplitBlocks(output))
        {
            var fields = ParseBlock(block);
            if (fields.Count == 0)
                continue;

            var instanceId = Get(fields, "InstanceId");
            var driverName = Get(fields, "DriverName");
            if (string.IsNullOrEmpty(instanceId) && string.IsNullOrEmpty(driverName))
                continue; // not a device block

            var status = Get(fields, "Status");
            var problemCode = Get(fields, "ProblemCode");
            var statusText = string.IsNullOrEmpty(problemCode) ? status : $"{status} ({problemCode})";

            devices.Add(new InstalledDriverInfo
            {
                Name = Path.GetFileNameWithoutExtension(driverName),
                PublishedName = driverName,
                ClassName = Get(fields, "ClassName"),
                Provider = Get(fields, "Provider"),
                Version = string.Empty,
                SignerName = Get(fields, "SignerName"),
                FilePath = instanceId, // reuse FilePath for the instance id on device listings
                Status = statusText,
                RawDate = statusText
            });
        }

        return devices;
    }

    /// <summary>
    /// Determines whether pnputil output or an exit code indicates a required restart.
    /// </summary>
    public static bool IsRebootRequired(int exitCode, string output)
    {
        if (exitCode == ExitCodeRebootRequired)
            return true;

        return RestartMarkers.Any(m => output.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Extracts published driver names (oemXX.inf) mentioned in pnputil output lines such as
    /// "Published Name: oem12.inf" — used to find which package was just added.
    /// </summary>
    public static string? ExtractPublishedName(string output)
    {
        foreach (var block in SplitBlocks(output))
        {
            var fields = ParseBlock(block);
            var published = Get(fields, "PublishedName");
            if (!string.IsNullOrEmpty(published))
                return published;
        }

        return null;
    }

    // ─── Internals ─────────────────────────────────────────────────────

    /// <summary>
    /// Locale-independent positional fallback for a driver block: the first two label/value lines
    /// ending with ".inf" carry the published name and the original name. Labels are stripped by
    /// taking the value after the last colon. Returns empty strings when the block does not look
    /// like a driver block.
    /// </summary>
    private static (string PublishedName, string OriginalName) ParseDriverBlockPositional(string block)
    {
        var infLines = block
            .Split('\n')
            .Select(l =>
            {
                var trimmed = l.Trim();
                var colonIdx = trimmed.LastIndexOf(':');
                return colonIdx >= 0 && colonIdx + 1 < trimmed.Length ? trimmed[(colonIdx + 1)..].Trim() : trimmed;
            })
            .Where(l => l.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) && !l.Contains(':'))
            .ToList();

        if (infLines.Count < 2)
            return (string.Empty, string.Empty);

        return (infLines[0], infLines[1]);
    }

    /// <summary>
    /// Locale-independent version extraction: finds the first dot-separated numeric token that
    /// looks like a driver version (2+ components) anywhere in the block.
    /// </summary>
    private static string ExtractVersionPositional(string block)
    {
        foreach (var rawLine in block.Split('\n'))
        {
            var line = rawLine.Trim();
            var colonIdx = line.IndexOf(':');
            if (colonIdx >= 0 && colonIdx + 1 < line.Length)
                line = line[(colonIdx + 1)..].Trim();

            foreach (var token in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = token.Split('.');
                if (parts.Length >= 2 && parts.All(p => p.Length > 0 && p.All(char.IsAsciiDigit) && p.Length <= 10))
                {
                    return token;
                }
            }
        }

        return string.Empty;
    }

    private static IEnumerable<string> SplitBlocks(string output)
    {
        var current = new List<string>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                if (current.Count > 0)
                {
                    yield return string.Join('\n', current);
                    current.Clear();
                }

                continue;
            }

            current.Add(line);
        }

        if (current.Count > 0)
            yield return string.Join('\n', current);
    }

    private static Dictionary<string, string> ParseBlock(string block)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var rawLine in block.Split('\n'))
        {
            var colonIdx = rawLine.IndexOf(':');
            if (colonIdx <= 0)
                continue;

            var label = rawLine[..colonIdx].Trim();
            var value = rawLine[(colonIdx + 1)..].Trim();

            foreach (var (canonical, aliases) in FieldAliases)
            {
                if (aliases.Any(a => label.Equals(a, StringComparison.OrdinalIgnoreCase)) &&
                    !fields.ContainsKey(canonical))
                {
                    fields[canonical] = value;
                    break;
                }
            }
        }

        return fields;
    }

    private static string Get(Dictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out var value) ? value : string.Empty;

    /// <summary>
    /// Splits a "Driver Version" field value into (version, date). Win11 renders it as
    /// "&lt;locale date&gt; &lt;a.b.c.d&gt;"; older builds render just "&lt;a.b.c.d&gt;".
    /// The version is the last whitespace-separated token consisting of digits and dots.
    /// </summary>
    private static (string Version, DateTime? Date) SplitDriverVersion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (string.Empty, null);

        var tokens = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var version = string.Empty;
        DateTime? date = null;
        var dateParts = new List<string>();

        foreach (var token in tokens)
        {
            if (version.Length == 0 && IsDotSeparatedNumbers(token))
            {
                version = token;
            }
            else
            {
                dateParts.Add(token);
            }
        }

        if (dateParts.Count > 0 && TryParseDate(string.Join(' ', dateParts)) is { } parsed)
            date = parsed;

        return (version, date);
    }

    private static bool IsDotSeparatedNumbers(string token)
    {
        if (string.IsNullOrEmpty(token) || !char.IsAsciiDigit(token[0]))
            return false;

        return token.Split('.').All(part =>
            part.Length > 0 && part.All(char.IsAsciiDigit) && part.Length <= 10);
    }

    private static DateTime? TryParseDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        // pnputil renders dates in the user locale ("9/22/2023" / "2023/9/22" / "2023-09-22").
        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var invariant))
            return invariant;

        if (DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.None, out var current))
            return current;

        return null;
    }
}
