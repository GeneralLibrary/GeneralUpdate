using System;
using System.IO;

namespace GeneralUpdate.Core.FileSystem;

/// <summary>
/// Resolves the per-installation persistent state directory that holds downloaded update
/// packages, the report outbox and diagnostics. The directory lives outside the installation
/// tree so package files never share the backup root, and falls back to the system temporary
/// directory when the user profile exposes no writable application-data location.
/// </summary>
/// <remarks>
/// Layout: <c>{root}/packages/{attemptId}/</c> for downloaded packages,
/// <c>{root}/reports/</c> for the write-ahead report queue and
/// <c>{root}/diagnostics/</c> for local diagnostic events.
/// </remarks>
public static class UpdateStateDirectory
{
    private const string RootName = "GeneralUpdate";

    /// <summary>
    /// Returns (and creates) the state root for an installation. <paramref name="overrideRoot"/>
    /// wins when provided; otherwise <c>%LOCALAPPDATA%</c> is used, falling back to
    /// <see cref="Path.GetTempPath"/> when the special folder is unavailable.
    /// </summary>
    public static string ForInstall(string installPath, string? overrideRoot = null)
    {
        var scope = InstallScope.Compute(installPath);
        var basePath = overrideRoot;
        if (string.IsNullOrWhiteSpace(basePath))
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            basePath = string.IsNullOrWhiteSpace(appData) ? Path.GetTempPath() : appData;
        }

        var root = Path.Combine(Path.GetFullPath(basePath), RootName, scope);
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>Returns (and creates) the package directory for one update attempt.</summary>
    public static string PackagesDirectory(string stateRoot, Guid attemptId)
        => Ensure(Path.Combine(stateRoot, "packages", attemptId.ToString("N")));

    /// <summary>Returns (and creates) the write-ahead report queue directory.</summary>
    public static string ReportsDirectory(string stateRoot)
        => Ensure(Path.Combine(stateRoot, "reports"));

    /// <summary>Returns (and creates) the local diagnostics directory.</summary>
    public static string DiagnosticsDirectory(string stateRoot)
        => Ensure(Path.Combine(stateRoot, "diagnostics"));

    /// <summary>
    /// Deletes package directories untouched for longer than <paramref name="maxAge"/>
    /// (default 7 days). Active attempts keep writing into their directory, so a recent
    /// write time is a reliable liveness signal and no journal cross-check is required.
    /// Deletion failures are logged and never thrown — cleanup is best effort.
    /// </summary>
    public static void CleanupStalePackages(string stateRoot, TimeSpan? maxAge = null)
    {
        var packagesRoot = Path.Combine(stateRoot, "packages");
        if (!Directory.Exists(packagesRoot)) return;

        var cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromDays(7));
        foreach (var directory in Directory.GetDirectories(packagesRoot))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(directory) >= cutoff) continue;
                StorageManager.DeleteDirectory(directory);
            }
            catch (Exception ex)
            {
                GeneralTracer.Warn($"UpdateStateDirectory: failed to delete stale package directory '{directory}': {ex.Message}");
            }
        }
    }

    private static string Ensure(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }
}
