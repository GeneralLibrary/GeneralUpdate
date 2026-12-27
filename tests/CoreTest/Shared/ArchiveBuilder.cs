using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace CoreTest.Shared;

/// <summary>
///     Builds real zip archives on the fly for pipeline/strategy tests — the whole CoreTest
///     suite deliberately signs in no binary fixtures (archives are always created at runtime
///     in a per-test temp root), so this builder keeps that convention while removing the
///     per-test ZipFile.Open boilerplate.
/// </summary>
public static class ArchiveBuilder
{
    /// <summary>Creates a zip at <paramref name="path"/> from flat name→content entries.</summary>
    public static string CreateZip(string path, params (string Name, string Content)[] entries)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        using (var writer = new StreamWriter(archive.CreateEntry(name).Open()))
        {
            writer.Write(content);
        }

        return path;
    }

    /// <summary>Creates a zip from a physical directory (recursive), like the updater packages do.</summary>
    public static string CreateZipFromDirectory(string path, string sourceDirectory)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        ZipFile.CreateFromDirectory(sourceDirectory, path);
        return path;
    }

    /// <summary>Creates a zip whose entry data is arbitrary binary content.</summary>
    public static string CreateZipWithBytes(string path, params (string Name, byte[] Content)[] entries)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        using (var stream = archive.CreateEntry(name).Open())
        {
            stream.Write(content, 0, content.Length);
        }

        return path;
    }

    /// <summary>Upper-case SHA-256 of a file, the same convention the framework uses for hashes.</summary>
    public static string Sha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>Writes a text file and returns its full path.</summary>
    public static string WriteFile(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>
    ///     A minimal "old app tree" used as an installation directory before an update:
    ///     one executable-ish marker file plus one data file.
    /// </summary>
    public static string CreateInstallTree(string installPath, string appState = "before-update")
    {
        Directory.CreateDirectory(installPath);
        File.WriteAllText(Path.Combine(installPath, "App.exe"), "old-binary");
        File.WriteAllText(Path.Combine(installPath, "app-state.txt"), appState);
        return installPath;
    }
}
