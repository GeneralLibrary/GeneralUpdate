namespace GeneralUpdate.Drivelution.Core.Utilities;

/// <summary>
/// How backup directory paths are compared and normalized.
/// </summary>
internal static class BackupPaths
{
    /// <summary>
    /// Windows file systems do not distinguish case; the others this library runs on do.
    /// </summary>
    public static StringComparison Comparison { get; } =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// The absolute form of a directory path, without trailing separators — a file-system root
    /// ("C:\", "/") keeps the one it consists of.
    /// </summary>
    public static string Canonicalize(string path)
    {
        var full = Path.GetFullPath(path);
        return string.Equals(Path.GetPathRoot(full), full, Comparison)
            ? full
            : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="directory"/> itself or lies beneath it.
    /// </summary>
    public static bool IsSameOrBeneath(string path, string directory)
    {
        var candidate = Canonicalize(path);
        var root = Canonicalize(directory);
        if (string.Equals(candidate, root, Comparison))
            return true;

        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, Comparison);
    }
}
