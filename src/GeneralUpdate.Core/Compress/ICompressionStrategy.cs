using System.Text;

namespace GeneralUpdate.Core.Compress;

/// <summary>
/// A single archive-format compression strategy. All built-in formats are served by
/// <see cref="GeneralZipCompressionStrategy"/> (GeneralZip-backed); custom formats can
/// be plugged in by implementing this interface and assigning
/// <see cref="CompressProvider.CustomStrategyFactory" />.
/// </summary>
public interface ICompressionStrategy
{
    /// <summary>
    /// Creates an archive at <paramref name="destinationPath"/> from <paramref name="sourcePath"/>.
    /// </summary>
    /// <param name="sourcePath">Source file or directory.</param>
    /// <param name="destinationPath">Archive path to create (overwritten when it exists).</param>
    /// <param name="includeRootDirectory">When <paramref name="sourcePath"/> is a directory:
    /// <c>true</c> nests entries under the directory name, <c>false</c> archives its contents at the root.</param>
    /// <param name="encoding">Entry-name encoding. <c>null</c> uses UTF-8.</param>
    /// <param name="password">Optional archive password. Only honored by formats with encrypted-write
    /// capability (ZIP/7Z); silently ignored for non-encryptable formats.</param>
    void Compress(string sourcePath, string destinationPath, bool includeRootDirectory, Encoding? encoding, string? password = null);

    /// <summary>
    /// Extracts <paramref name="archivePath"/> into <paramref name="destinationPath"/>.
    /// </summary>
    /// <param name="archivePath">Archive to extract. A missing archive is a documented no-op.</param>
    /// <param name="destinationPath">Destination directory (created when absent; existing files overwritten).</param>
    /// <param name="encoding">Entry-name encoding. <c>null</c> uses UTF-8.</param>
    /// <param name="password">Optional archive password. Ignored for formats without encrypted-read
    /// capability (e.g. TAR/GZ); required for encrypted ZIP/7Z/RAR archives.</param>
    void Decompress(string archivePath, string destinationPath, Encoding? encoding, string? password = null);
}
