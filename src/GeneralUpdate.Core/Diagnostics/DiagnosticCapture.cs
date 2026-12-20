using System;
using GeneralUpdate.Core.Download.Reporting;

namespace GeneralUpdate.Core.Diagnostics;

/// <summary>
/// Failure-context capture wrapper shared by the update strategies: diagnostics must
/// never throw into the update flow, so every capture failure is downgraded to a trace
/// warning carrying the calling component's name.
/// </summary>
internal static class DiagnosticCapture
{
    /// <summary>Persists a failure context for later upload. Never throws.</summary>
    /// <param name="uploader">Configured uploader, or null when diagnostics are opt-out.</param>
    /// <param name="component">Calling component name used in the trace message.</param>
    /// <param name="context">The failure context to persist.</param>
    public static void Capture(DiagnosticUploader? uploader, string component, DiagnosticFailureContext context)
    {
        try
        {
            if (uploader == null) return;
            uploader.Capture(context);
        }
        catch (Exception captureEx)
        {
            GeneralTracer.Warn($"{component}: diagnostic capture failed: {captureEx.Message}");
        }
    }
}
