using System.IO;
using System.Text;

namespace GeneralUpdate.Core.Diagnostics;

/// <summary>
/// Failure context recorded in a diagnostic bundle (schema 3, <c>kind=update</c>).
/// Written both into <c>failure.json</c> and embedded into <c>manifest.json</c>.
/// Message content must stay sanitized: no URLs, credentials or stack traces.
/// </summary>
public sealed class DiagnosticFailureContext
{
    /// <summary>Operation that failed: Download, Verify, Extract, Apply, Verify (startup self-check), Rollback or Update (unknown).</summary>
    public string Phase { get; set; } = "Update";

    /// <summary>Failure category, matching <c>FailureCategory</code> values; null when not classified.</summary>
    public int? Category { get; set; }

    /// <summary>Update record the failed attempt belongs to, when known.</summary>
    public int? RecordId { get; set; }

    /// <summary>Record type for <see cref="RecordId"/>: 1 = polled upgrade, 2 = push.</summary>
    public int? RecordType { get; set; }

    /// <summary>Journal attempt identity (D format), when an attempt was open.</summary>
    public string? AttemptId { get; set; }

    public string ClientVersion { get; set; } = string.Empty;

    public string TargetVersion { get; set; } = string.Empty;

    /// <summary>Exception type name; never the exception data or stack.</summary>
    public string? ExceptionType { get; set; }

    /// <summary>Sanitized exception message.</summary>
    public string? Message { get; set; }
}
