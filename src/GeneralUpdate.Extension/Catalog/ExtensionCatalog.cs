using GeneralUpdate.Extension.Common.Enums;
using GeneralUpdate.Extension.Core;
using GeneralUpdate.Extension.Catalog;
using GeneralUpdate.Extension.Download;
using GeneralUpdate.Extension.Compatibility;
using GeneralUpdate.Extension.Dependencies;
using GeneralUpdate.Extension.Communication;
using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Utilities;
using Newtonsoft.Json;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;

namespace GeneralUpdate.Extension.Catalog;

/// <summary>
/// Implementation of extension catalog for managing installed extensions
/// </summary>
public class ExtensionCatalog : IExtensionCatalog
{
    private const string ManifestFileName = "manifest.json";
    private const string ActiveVersionFileName = ".active";
    private const string BackupFolderName = ".backup";

    private readonly Dictionary<string, ExtensionMetadata> _installedExtensions = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _catalogPath;
    private readonly bool _sideBySideVersions;
    private readonly string _crossProcessLockPath;
    private readonly object _lock = new();

    /// <summary>How long catalog operations wait for the cross-process lock before failing.</summary>
    public static readonly TimeSpan CrossProcessLockTimeout = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _crossProcessLockTimeout;

    /// <summary>
    /// Initialize extension catalog
    /// </summary>
    /// <param name="catalogPath">Path to extensions directory</param>
    /// <param name="sideBySideVersions">
    /// Load/save manifests using the side-by-side layout ({name}/{version}/manifest.json with an
    /// .active pointer) instead of the legacy {name}/manifest.json layout. Must match the host's
    /// <see cref="ExtensionHostOptions.SideBySideVersions"/> setting.
    /// </param>
    /// <param name="crossProcessLockTimeout">
    /// Max wait for the cross-process catalog lock. Lower it in single-process setups to fail fast.
    /// </param>
    public ExtensionCatalog(string catalogPath, bool sideBySideVersions = false, TimeSpan? crossProcessLockTimeout = null)
    {
        _catalogPath = catalogPath;
        _sideBySideVersions = sideBySideVersions;
        _crossProcessLockTimeout = crossProcessLockTimeout ?? CrossProcessLockTimeout;
        _crossProcessLockPath = Path.Combine(catalogPath, ".catalog.lock");
    }

    /// <inheritdoc/>
    public void LoadInstalledExtensions()
    {
        lock (_lock)
        using (Concurrency.FileLock.Acquire(_crossProcessLockPath, _crossProcessLockTimeout))
        {
            if (!Directory.Exists(_catalogPath))
            {
                return;
            }

            try
            {
                _installedExtensions.Clear();

                // Traverse all subdirectories under _catalogPath
                var extensionDirs = Directory.GetDirectories(_catalogPath);

                foreach (var extensionDir in extensionDirs)
                {
                    if (Path.GetFileName(extensionDir).Contains(BackupFolderName)) continue;

                    // Clean up orphaned temp files from interrupted atomic writes
                    CleanOrphanedTempFiles(extensionDir);

                    TryLoadExtensionDirectory(extensionDir);
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to load extensions catalog: {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// Loads one extension directory. A corrupt or missing manifest skips the directory with a
    /// warning instead of failing the whole catalog load — one bad package must not take down
    /// the other installed extensions.
    /// </summary>
    private void TryLoadExtensionDirectory(string extensionDir)
    {
        try
        {
            var manifestPath = Path.Combine(extensionDir, ManifestFileName);

            if (File.Exists(manifestPath))
            {
                AddFromManifestFile(extensionDir, manifestPath);
                return;
            }

            if (_sideBySideVersions)
            {
                var activeVersion = TryReadActiveVersion(extensionDir);
                if (!string.IsNullOrEmpty(activeVersion))
                {
                    var versionManifest = Path.Combine(extensionDir, activeVersion, ManifestFileName);
                    if (File.Exists(versionManifest))
                    {
                        AddFromManifestFile(extensionDir, versionManifest);
                        return;
                    }
                }

                // No (valid) pointer — fall back to the highest version directory with a manifest.
                var best = Directory.GetDirectories(extensionDir)
                    .Select(d => new { Dir = d, Manifest = Path.Combine(d, ManifestFileName) })
                    .Where(x => File.Exists(x.Manifest))
                    .OrderByDescending(x => Semver.TryParse(Path.GetFileName(x.Dir), out var v) ? v.ToString() : Path.GetFileName(x.Dir), SemverComparer.Instance)
                    .FirstOrDefault();

                if (best != null)
                {
                    AddFromManifestFile(extensionDir, best.Manifest);
                }
            }
        }
        catch (Exception ex)
        {
            // One unreadable manifest must not abort loading the rest of the catalog.
            GeneralTracer.Warn($"ExtensionCatalog: skipping unreadable extension directory '{extensionDir}'. {ex.Message}");
        }
    }

    private void AddFromManifestFile(string extensionDir, string manifestPath)
    {
        try
        {
            var json = File.ReadAllText(manifestPath);
            var extension = JsonConvert.DeserializeObject<ExtensionMetadata>(json);

            if (extension != null && !string.IsNullOrEmpty(extension.Id))
            {
                _installedExtensions[extension.Id] = extension;
            }
            else
            {
                GeneralTracer.Warn($"ExtensionCatalog: manifest at '{manifestPath}' has no Id; skipped.");
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"ExtensionCatalog: corrupt manifest at '{manifestPath}' skipped. {ex.Message}");
        }
    }

    /// <summary>Reads the active version marker ({name}/.active) for side-by-side layouts.</summary>
    private static string TryReadActiveVersion(string extensionDir)
    {
        try
        {
            var pointerPath = Path.Combine(extensionDir, ActiveVersionFileName);
            if (!File.Exists(pointerPath)) return string.Empty;
            return File.ReadAllText(pointerPath).Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <inheritdoc/>
    public List<ExtensionMetadata> GetInstalledExtensions()
    {
        lock (_lock)
        {
            return _installedExtensions.Values.ToList();
        }
    }

    /// <inheritdoc/>
    public List<ExtensionMetadata> GetInstalledExtensionsByPlatform(TargetPlatform platform)
    {
        lock (_lock)
        {
            return _installedExtensions.Values
                .Where(e => (e.SupportedPlatforms & platform) != 0)
                .ToList();
        }
    }

    /// <inheritdoc/>
    public ExtensionMetadata? GetInstalledExtensionById(string extensionId)
    {
        lock (_lock)
        {
            return _installedExtensions.TryGetValue(extensionId, out var extension) ? extension : null;
        }
    }

    /// <inheritdoc/>
    public void AddOrUpdateInstalledExtension(ExtensionMetadata extension)
    {
        lock (_lock)
        {
            _installedExtensions[extension.Id] = extension;
            SaveCatalog();
        }
    }

    /// <inheritdoc/>
    public void RemoveInstalledExtension(string extensionId)
    {
        lock (_lock)
        {
            if (_installedExtensions.TryGetValue(extensionId, out var extension))
            {
                _installedExtensions.Remove(extensionId);

                // Remove the extension directory if it exists
                try
                {
                    var extensionDirName = GetExtensionRootDirectoryName(extension);
                    var extensionDir = Path.Combine(_catalogPath, extensionDirName);

                    if (Directory.Exists(extensionDir))
                    {
                        Directory.Delete(extensionDir, true);
                    }
                }
                catch (Exception ex)
                {
                    // Silently ignore directory cleanup failures
                    // The extension is already removed from the in-memory catalog,
                    // but trace the failure — stale files may collide with a reinstall.
                    GeneralTracer.Warn($"ExtensionCatalog: failed to delete extension directory for '{extensionId}'. {ex.Message}");
                }
            }
        }
    }

    private void SaveCatalog()
    {
        try
        {
            using (Concurrency.FileLock.Acquire(_crossProcessLockPath, _crossProcessLockTimeout))
            {
            // Ensure the catalog directory exists
            if (!Directory.Exists(_catalogPath))
            {
                Directory.CreateDirectory(_catalogPath);
            }

            // Save each extension using atomic write (temp file -> rename)
            foreach (var extension in _installedExtensions.Values)
            {
                var extensionDir = GetExtensionDirectory(extension);
                var extensionRootDir = Path.Combine(_catalogPath, GetExtensionRootDirectoryName(extension));

                if (!Directory.Exists(extensionDir))
                {
                    Directory.CreateDirectory(extensionDir);
                }

                var manifestPath = Path.Combine(extensionDir, ManifestFileName);
                var tempPath = manifestPath + ".tmp";
                var json = JsonConvert.SerializeObject(extension, Formatting.Indented);

                // Atomic write: write to temp file, then replace the real file
                // netstandard2.0 File.Move doesn't support overwrite, so delete first
                File.WriteAllText(tempPath, json);
                if (File.Exists(manifestPath))
                {
                    File.Delete(manifestPath);
                }
                File.Move(tempPath, manifestPath);

                // Maintain the active-version pointer for side-by-side layouts
                if (_sideBySideVersions)
                {
                    var pointerPath = Path.Combine(extensionRootDir, ActiveVersionFileName);
                    var pointerTmp = pointerPath + ".tmp";
                    File.WriteAllText(pointerTmp, extension.Version ?? string.Empty);
                    if (File.Exists(pointerPath))
                    {
                        File.Delete(pointerPath);
                    }
                    File.Move(pointerTmp, pointerPath);
                }
            }
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to save extensions catalog: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Directory that stores an extension's manifest. Legacy layout: {catalogPath}/{name}/.
    /// Side-by-side layout: {catalogPath}/{name}/{version}/.
    /// </summary>
    private string GetExtensionDirectory(ExtensionMetadata extension)
    {
        var rootName = GetExtensionRootDirectoryName(extension);
        var version = extension.Version;
        if (_sideBySideVersions && !string.IsNullOrWhiteSpace(version))
        {
            return Path.Combine(_catalogPath, rootName, SanitizeDirectoryName(version!));
        }
        return Path.Combine(_catalogPath, rootName);
    }

    /// <summary>
    /// Top-level directory name for an extension (sanitized name, or the ID when the name is unset).
    /// </summary>
    private string GetExtensionRootDirectoryName(ExtensionMetadata extension)
    {
        var baseName = !string.IsNullOrEmpty(extension.Name) ? extension.Name : extension.Id;
        return SanitizeDirectoryName(baseName ?? "unknown");
    }

    /// <summary>
    /// Clean up orphaned .tmp files from interrupted atomic writes.
    /// </summary>
    private static void CleanOrphanedTempFiles(string directoryPath)
    {
        try
        {
            foreach (var tmpFile in Directory.GetFiles(directoryPath, "*.tmp"))
            {
                File.Delete(tmpFile);
            }
        }
        catch
        {
            // Best-effort cleanup; non-critical
        }
    }

    /// <summary>
    /// Sanitize a string to be safe for use as a directory name
    /// </summary>
    private string SanitizeDirectoryName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "unknown";
        }

        // Remove or replace invalid filesystem characters
        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitized = string.Join("_", name.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries));

        // Ensure the name is not empty after sanitization
        return string.IsNullOrEmpty(sanitized) ? "unknown" : sanitized;
    }
}
