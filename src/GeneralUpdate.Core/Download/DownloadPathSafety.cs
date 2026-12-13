using System;
using System.IO;

namespace GeneralUpdate.Core.Download;

/// <summary>
/// Defensive validation for server-provided package file names.
/// A name must address a single file inside the download directory — never a
/// relative path, a rooted path, a ".." entry, or a name carrying characters
/// illegal on the current platform.
/// </summary>
internal static class DownloadPathSafety
{
    /// <summary>
    /// Returns <c>true</c> when <paramref name="fileName"/> is a plain file name
    /// without any directory or volume component. The backslash is rejected on
    /// every platform: it is a Windows separator, and a server-supplied name
    /// carrying it is never a plain file name.
    /// </summary>
    public static bool IsValidFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        if (fileName is "." or "..") return false;
        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        // GetInvalidFileNameChars on non-Windows platforms does not include the
        // separators, so reject them explicitly on every platform. Backslash is
        // a separator on Windows and a red flag on any platform.
        if (fileName.IndexOf('\\') >= 0 ||
            fileName.IndexOf(Path.DirectorySeparatorChar) >= 0 ||
            fileName.IndexOf(Path.AltDirectorySeparatorChar) >= 0)
            return false;
        if (Path.IsPathRooted(fileName)) return false;
        return true;
    }

    /// <summary>
    /// Reduces a possibly path-qualified server value to its final file name segment.
    /// Returns null when no safe segment can be derived (caller then fails the asset
    /// instead of writing outside the download directory).
    /// </summary>
    public static string? ToSafeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var segment = Path.GetFileName(name.Replace('\\', Path.DirectorySeparatorChar)
                                           .Replace('/', Path.DirectorySeparatorChar));
        return IsValidFileName(segment) ? segment : null;
    }
}
