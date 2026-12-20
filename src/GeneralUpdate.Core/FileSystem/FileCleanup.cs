using System;
using System.IO;

namespace GeneralUpdate.Core.FileSystem;

/// <summary>
/// Best-effort deletion shared by the diagnostics, journal and reporting subsystems.
/// Cleanup failures are logged with the calling component's name and never thrown —
/// a failed delete must never take down the update flow that asked for it.
/// </summary>
internal static class FileCleanup
{
    /// <summary>Deletes a file if it exists, clearing read-only attributes first. Never throws.</summary>
    /// <param name="path">File to delete.</param>
    /// <param name="component">Calling component name used in the trace message.</param>
    public static void TryDeleteFile(string path, string component)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"{component}: failed to delete '{path}': {ex.Message}");
        }
    }

    /// <summary>Deletes a directory tree if it exists. Never throws.</summary>
    /// <param name="path">Directory to delete; null/empty/missing paths are no-ops.</param>
    /// <param name="component">Calling component name used in the trace message.</param>
    public static void TryDeleteDirectory(string? path, string component)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try
        {
            StorageManager.DeleteDirectory(path);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"{component}: failed to delete directory '{path}': {ex.Message}");
        }
    }
}
