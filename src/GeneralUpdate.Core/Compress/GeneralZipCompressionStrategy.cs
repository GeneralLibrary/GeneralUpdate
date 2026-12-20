using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GeneralZip;
using GeneralZip.Abstractions;
using GeneralUpdate.Core.Configuration;

// Alias: the facade type name collides with its own root namespace in name resolution.
using GeneralZipFacade = global::GeneralZip.GeneralZip;

namespace GeneralUpdate.Core.Compress;

/// <summary>
/// GeneralZip-backed <see cref="ICompressionStrategy"/> covering every format in
/// <see cref="Configuration.Format"/> (zip/7z/rar/tar/tar.gz/tar.bz2/gz/bz2/xz/zst/lz4/br/cpio/iso/cab).
/// </summary>
/// <remarks>
/// <para>
/// Passwords are honored only for formats whose GeneralZip capabilities include
/// <c>EncryptedRead</c>/<c>EncryptedWrite</c> (ZIP and 7Z); for non-encryptable formats
/// (TAR/GZ/BZ2/…) a supplied password is skipped rather than failing the operation
/// (requirement: 不支持密码的压缩格式可跳过). ZIP archives written with a password use
/// WinZip AES-256. Missing archives are a documented no-op on decompress.
/// </para>
/// <para>
/// Read-only formats (RAR/ISO/CAB — and any format without the Write capability) cannot
/// be produced; single-entry codec formats (GZIP/BZIP2/XZ/ZSTD/LZ4/BROTLI) only accept a
/// single-file source, which is checked before anything on disk is touched.
/// </para>
/// <para>
/// Extraction replaces existing files. Read-only targets are the one case GeneralZip's plain
/// overwrite does not handle on Windows, so replacements are answered through its
/// <c>OverwriteQuery</c> event, which clears the read-only attribute of exactly the files that
/// are about to be replaced — the behavior of the ZipArchive implementation this class replaced.
/// </para>
/// <para>
/// Path-traversal protection ("zip slip") is provided by GeneralZip's entry path resolver
/// (absolute paths, drive-letter roots and root-crossing ".." segments are rejected, and
/// reparse points are validated before use).
/// </para>
/// </remarks>
public class GeneralZipCompressionStrategy : ICompressionStrategy
{
    /// <summary>Path comparison for the source/destination checks: Windows file systems do not distinguish case.</summary>
    private static readonly StringComparison PathComparison =
        Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly HashSet<Format> SingleFileFormats = new()
    {
        Format.GZip, Format.BZip2, Format.Xz, Format.Zstd, Format.Lz4, Format.Brotli
    };

    private readonly Format _format;

    public GeneralZipCompressionStrategy(Format format)
    {
        _format = format;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">
    /// Thrown when the destination is the source file itself or lies inside the source directory.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// Thrown for read-only formats, and when a single-entry codec format is given a directory.
    /// </exception>
    public void Compress(string sourcePath, string destinationPath, bool includeRootDirectory, Encoding? encoding, string? password = null)
    {
        try
        {
            if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
            {
                GeneralTracer.Warn($"GeneralZipCompressionStrategy.Compress: source '{sourcePath}' does not exist, skipping compression.");
                return;
            }

            var formatName = _format.ToFormatName();
            var formatInfo = GeneralZipFormatRegistry.Default.FindByName(formatName)?.Info
                ?? throw new UnsupportedFormatException($"Format '{formatName}' is not registered in GeneralZip (native core missing?).");

            // Read-only formats cannot be produced (RAR/ISO/CAB and friends).
            if (!formatInfo.CanWrite)
                throw new NotSupportedException($"Format '{formatName}' is read-only and cannot be used to create update packages.");

            ValidateSourceAndDestination(sourcePath, destinationPath, formatName);

            // Replace semantics: the old ZipArchiveMode.Update path merged/replaced into an
            // existing archive; callers always pass a fresh destination, so a plain rewrite
            // preserves the effective behavior without GeneralZip's append machinery.
            if (File.Exists(destinationPath))
            {
                File.SetAttributes(destinationPath, FileAttributes.Normal);
                File.Delete(destinationPath);
            }

            var isZip = _format == Format.Zip;
            var usePassword = !string.IsNullOrEmpty(password) && formatInfo.CanWriteEncrypted;
            if (!string.IsNullOrEmpty(password) && !formatInfo.CanWriteEncrypted)
            {
                GeneralTracer.Info($"GeneralZipCompressionStrategy.Compress: format '{formatName}' does not support encryption; ignoring the supplied password.");
            }

            var encodingOrDefault = encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

            // Explicit formatName (extension inference alone cannot disambiguate magic-less
            // formats like BROTLI, and the server-sent format field is authoritative).
            using (var writer = GeneralZipWriter.CreateNew(destinationPath, options =>
            {
                options.EntryNameEncoding = encodingOrDefault;

                if (usePassword)
                {
                    options.Password = password;
                    // ZIP requires an explicit algorithm when a password is set; 7Z encrypts
                    // with its password-only AES-256 path and must not be given an algorithm id.
                    if (isZip)
                        options.EncryptionAlgorithm = "WinZipAES256";
                }
            }, formatName))
            {
                if (File.Exists(sourcePath))
                {
                    writer.AddFile(sourcePath, Path.GetFileName(sourcePath));
                }
                else
                {
                    var rootName = new DirectoryInfo(sourcePath).Name;
                    writer.AddDirectory(sourcePath, entryPrefix: includeRootDirectory ? rootName : null);
                }

                writer.Finish();
            }
        }
        catch (Exception exception) when (exception is not NotSupportedException and not OperationCanceledException and not ArgumentException)
        {
            GeneralTracer.Error("The Compress method in the GeneralZipCompressionStrategy class throws an exception.", exception);
            throw new InvalidOperationException($"Failed to compress archive: {exception.Message}", exception);
        }
    }

    /// <inheritdoc />
    public void Decompress(string archivePath, string destinationPath, Encoding? encoding, string? password = null)
    {
        try
        {
            var dirSeparatorChar = Path.DirectorySeparatorChar.ToString();
            destinationPath = destinationPath.EndsWith(dirSeparatorChar) ? destinationPath : destinationPath + dirSeparatorChar;

            var directoryInfo = new DirectoryInfo(destinationPath);
            if (!directoryInfo.Exists)
            {
                directoryInfo.Create();
            }

            var fileInfo = new FileInfo(archivePath);
            if (!fileInfo.Exists)
            {
                // Documented contract (see GeneralZipCompressionStrategyTests.Decompress_ZipFileNotFound_ReturnsWithoutError):
                // a missing archive is a no-op, not an exception. Trace it so the
                // "nothing extracted" outcome is diagnosable.
                GeneralTracer.Warn($"GeneralZipCompressionStrategy.Decompress: archive '{archivePath}' does not exist, skipping extraction.");
                return;
            }

            var formatInfo = GeneralZipFacade.DetectFormat(archivePath);
            if (formatInfo == null)
                throw new UnsupportedFormatException($"Archive format could not be detected: {archivePath}");

            // Formats without encrypted-read capability silently ignore the password.
            var effectivePassword = formatInfo.CanReadEncrypted ? password : null;
            if (!string.IsNullOrEmpty(password) && !formatInfo.CanReadEncrypted)
            {
                GeneralTracer.Info($"GeneralZipCompressionStrategy.Decompress: format '{formatInfo.Name}' does not support encryption; ignoring the supplied password.");
            }

            // The reader form of the facade's Extract, so that each replacement can be answered:
            // existing files are overwritten (legacy behavior), after clearing a read-only
            // attribute, which FileMode.Create would otherwise fail on.
            using (var reader = GeneralZipReader.Open(archivePath, options =>
            {
                options.EntryNameEncoding = encoding;
                if (!string.IsNullOrEmpty(effectivePassword))
                    options.Password = effectivePassword;
            }, initialize: reader => reader.OverwriteQuery += (_, query) =>
            {
                ClearReadOnlyBeforeOverwrite(query.TargetPath);
                query.Action = OverwriteAction.Overwrite;
            }))
            {
                reader.ExtractToDirectory(destinationPath, new ExtractionOptions
                {
                    OverwritePolicy = OverwritePolicy.Ask
                });
            }
        }
        catch (Exception exception) when (exception is not NotSupportedException and not OperationCanceledException and not ArgumentException)
        {
            GeneralTracer.Error("The Decompress method in the GeneralZipCompressionStrategy class throws an exception.", exception);
            throw new Exception($"Failed to decompress archive: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Rejects the source/destination combinations that would destroy the input or produce a
    /// self-containing archive, and directories given to a single-entry codec. Runs before the
    /// destination is deleted, so a rejected call leaves the disk untouched.
    /// </summary>
    private void ValidateSourceAndDestination(string sourcePath, string destinationPath, string formatName)
    {
        var isFileSource = File.Exists(sourcePath);
        if (isFileSource && IsSamePath(sourcePath, destinationPath))
        {
            throw new ArgumentException(
                $"The destination '{destinationPath}' is the source file itself; compressing it would delete the only copy of the input.",
                nameof(destinationPath));
        }

        if (!isFileSource)
        {
            if (IsInsideDirectory(destinationPath, sourcePath))
            {
                throw new ArgumentException(
                    $"The destination '{destinationPath}' lies inside the source directory '{sourcePath}'; the archive would contain itself.",
                    nameof(destinationPath));
            }

            // GeneralZip accepts a directory holding a single file for these codecs and silently
            // drops its path, which is never what a caller asking for an archive meant.
            if (SingleFileFormats.Contains(_format))
            {
                throw new NotSupportedException(
                    $"Format '{formatName}' stores a single file and cannot archive the directory '{sourcePath}'; pass a file as the source.");
            }
        }
    }

    private static void ClearReadOnlyBeforeOverwrite(string targetPath)
    {
        try
        {
            if (File.Exists(targetPath))
                File.SetAttributes(targetPath, FileAttributes.Normal);
        }
        catch (Exception ex)
        {
            // Let GeneralZip attempt the overwrite and report the real failure.
            GeneralTracer.Warn($"GeneralZipCompressionStrategy.Decompress: could not clear the attributes of '{targetPath}' before overwriting it. {ex.Message}");
        }
    }

    private static string Canonical(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsSamePath(string left, string right) =>
        GeneralUpdate.Core.FileSystem.StorageManager.PathsEqual(Canonical(left), Canonical(right));

    private static bool IsInsideDirectory(string path, string directory)
    {
        var candidate = Canonical(path);
        var root = Canonical(directory);
        return !IsSamePath(path, directory)
               && candidate.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);
    }
}
