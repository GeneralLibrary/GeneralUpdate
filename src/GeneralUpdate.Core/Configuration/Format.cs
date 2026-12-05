using System;

namespace GeneralUpdate.Core.Configuration
{
    /// <summary>
    /// Compression format for update packages. Backed by GeneralZip — all values
    /// map to a GeneralZip-registered archive format. RAR/ISO/CAB are read-only
    /// (<see cref="Compress"/> for them throws); encryption is only honored for
    /// formats whose GeneralZip capabilities include <c>EncryptedRead</c>/<c>EncryptedWrite</c>
    /// (ZIP and 7Z today).
    /// </summary>
    public enum Format
    {
        /// <summary>ZIP compression format.</summary>
        Zip,
        /// <summary>7-Zip archive (native core; password = AES-256).</summary>
        SevenZip,
        /// <summary>RAR archive (native core, read-only).</summary>
        Rar,
        /// <summary>TAR (ustar) archive.</summary>
        Tar,
        /// <summary>gzip-compressed TAR.</summary>
        TarGz,
        /// <summary>bzip2-compressed TAR.</summary>
        TarBz2,
        /// <summary>gzip single-file compression.</summary>
        GZip,
        /// <summary>bzip2 single-file compression.</summary>
        BZip2,
        /// <summary>xz (LZMA2) single-file compression.</summary>
        Xz,
        /// <summary>Zstandard single-file compression.</summary>
        Zstd,
        /// <summary>LZ4 frame single-file compression.</summary>
        Lz4,
        /// <summary>Brotli single-file compression (detected by extension only — no magic bytes).</summary>
        Brotli,
        /// <summary>CPIO archive.</summary>
        Cpio,
        /// <summary>ISO 9660 image (read-only).</summary>
        Iso,
        /// <summary>CAB archive (read-only).</summary>
        Cab
    }

    /// <summary>
    /// Extension methods for <see cref="Format"/>.
    /// </summary>
    public static class FormatExtensions
    {
        /// <summary>
        /// Returns the file extension for the format (including leading dot).
        /// </summary>
        public static string ToExtension(this Format format) => format switch
        {
            Format.Zip => ".zip",
            Format.SevenZip => ".7z",
            Format.Rar => ".rar",
            Format.Tar => ".tar",
            Format.TarGz => ".tar.gz",
            Format.TarBz2 => ".tar.bz2",
            Format.GZip => ".gz",
            Format.BZip2 => ".bz2",
            Format.Xz => ".xz",
            Format.Zstd => ".zst",
            Format.Lz4 => ".lz4",
            Format.Brotli => ".br",
            Format.Cpio => ".cpio",
            Format.Iso => ".iso",
            Format.Cab => ".cab",
            _ => ".zip"
        };

        /// <summary>
        /// Returns the GeneralZip format registry name for the format (e.g. "ZIP", "7Z", "TAR.GZ").
        /// </summary>
        public static string ToFormatName(this Format format) => format switch
        {
            Format.Zip => "ZIP",
            Format.SevenZip => "7Z",
            Format.Rar => "RAR",
            Format.Tar => "TAR",
            Format.TarGz => "TAR.GZ",
            Format.TarBz2 => "TAR.BZ2",
            Format.GZip => "GZIP",
            Format.BZip2 => "BZIP2",
            Format.Xz => "XZ",
            Format.Zstd => "ZSTD",
            Format.Lz4 => "LZ4",
            Format.Brotli => "BROTLI",
            Format.Cpio => "CPIO",
            Format.Iso => "ISO",
            Format.Cab => "CAB",
            _ => "ZIP"
        };

        /// <summary>
        /// Maps a file extension (server-sent format field, e.g. ".zip", ".7z", ".tgz") to a
        /// <see cref="Format"/>. Matching is case-insensitive and accepts the extension with or
        /// without the leading dot. Compound extensions are matched before single ones
        /// (".tar.gz" wins over ".gz"). Unknown extensions yield <c>false</c>.
        /// </summary>
        public static bool TryFromExtension(string? extension, out Format format)
        {
            format = Format.Zip;
            if (string.IsNullOrWhiteSpace(extension)) return false;

            var value = extension.Trim().Trim('"');
            if (value.Length > 0 && value[0] != '.')
                value = "." + value;
            value = value.ToLowerInvariant();

            format = value switch
            {
                ".zip" => Format.Zip,
                ".7z" => Format.SevenZip,
                ".rar" => Format.Rar,
                ".tar" => Format.Tar,
                ".tar.gz" or ".tgz" => Format.TarGz,
                ".tar.bz2" or ".tbz2" or ".tbz" => Format.TarBz2,
                ".gz" or ".gzip" => Format.GZip,
                ".bz2" or ".bzip2" => Format.BZip2,
                ".xz" => Format.Xz,
                ".zst" or ".zstd" => Format.Zstd,
                ".lz4" => Format.Lz4,
                ".br" => Format.Brotli,
                ".cpio" => Format.Cpio,
                ".iso" => Format.Iso,
                ".cab" => Format.Cab,
                _ => Format.Zip
            };
            return value switch
            {
                ".zip" or ".7z" or ".rar" or ".tar" or ".tar.gz" or ".tgz"
                    or ".tar.bz2" or ".tbz2" or ".tbz" or ".gz" or ".gzip"
                    or ".bz2" or ".bzip2" or ".xz" or ".zst" or ".zstd"
                    or ".lz4" or ".br" or ".cpio" or ".iso" or ".cab" => true,
                _ => false
            };
        }

        /// <summary>
        /// Maps a file extension to a <see cref="Format"/>, falling back to
        /// <paramref name="fallback"/> (defaults to <see cref="Format.Zip"/>) when unknown.
        /// </summary>
        public static Format FromExtension(string? extension, Format fallback = Format.Zip)
            => TryFromExtension(extension, out var format) ? format : fallback;

        /// <summary>
        /// Brings a package name into the canonical form used by every stage that addresses a
        /// package file — download target, hash verification, extraction and cleanup: the archive
        /// extensions it ends with are removed and exactly the extension of <paramref name="format"/>
        /// is appended. A package named "release.tar" that is shipped as ZIP is therefore
        /// "release.zip" for all stages alike, never "release.tar.zip" for some of them.
        /// </summary>
        /// <param name="name">Package name or file name, with or without archive extensions.</param>
        /// <param name="format">The format the package is actually packaged in.</param>
        /// <returns>The name carrying exactly the extension of <paramref name="format"/>.</returns>
        public static string NormalizeArchiveFileName(string? name, Format format)
        {
            var extension = format.ToExtension();
            var current = (name ?? string.Empty).TrimEnd();
            for (int guard = 0; guard < All.Length; guard++)
            {
                var stripped = StripOneArchiveExtension(current);
                if (stripped.Length == current.Length)
                    break;
                current = stripped;
            }

            return current.Length == 0 ? extension : current + extension;
        }

        private static string StripOneArchiveExtension(string name)
        {
            // Compound extensions first, so that "a.tar.gz" loses ".tar.gz" and not just ".gz".
            foreach (var candidate in All)
            {
                var extension = candidate.ToExtension();
                if (name.Length >= extension.Length && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    return name.Substring(0, name.Length - extension.Length);
            }

            return name;
        }

        /// <summary>Every <see cref="Format"/>, compound extensions before the ones they end with.</summary>
        private static readonly Format[] All =
        {
            Format.TarGz, Format.TarBz2, Format.Zip, Format.SevenZip, Format.Rar, Format.Tar, Format.GZip,
            Format.BZip2, Format.Xz, Format.Zstd, Format.Lz4, Format.Brotli, Format.Cpio, Format.Iso, Format.Cab
        };
    }
}
