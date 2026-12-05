using System;
using System.IO;

namespace GeneralUpdate.Extension.Utilities;

/// <summary>
/// Turns server-provided names into directory names that cannot address anything but a direct
/// child of the directory they are combined with. The host's installation paths and the
/// catalog's manifest paths both go through here, so they always agree on where an extension lives.
/// </summary>
internal static class SafeNames
{
    /// <summary>
    /// The name used when nothing usable is left of the input.
    /// </summary>
    public const string Fallback = "unknown";

    /// <summary>
    /// Sanitizes a name for use as a directory name. File-system invalid characters become
    /// "_" and the result is never empty or made of dots only ("." and ".." would address the
    /// parent directory itself or the one above it); such remainders fall back to
    /// <see cref="Fallback"/>, so an extension installed under one name is found under that
    /// very name by the catalog.
    /// </summary>
    public static string DirectoryName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Fallback;
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitized = string.Join("_", name.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');

        return sanitized.Length == 0 ? Fallback : sanitized;
    }
}
