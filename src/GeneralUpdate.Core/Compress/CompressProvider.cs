using System;
using System.Text;
using GeneralUpdate.Core.Configuration;

namespace GeneralUpdate.Core.Compress;

/// <summary>
/// Static facade dispatching archive compression/decompression to the strategy for
/// the requested <see cref="Configuration.Format"/>. All formats are served by the
/// GeneralZip-backed <see cref="GeneralZipCompressionStrategy"/>.
/// </summary>
public class CompressProvider
{
    private CompressProvider() { }

    /// <summary>Creates an archive from <paramref name="sourcePath"/> without a password.</summary>
    public static void Compress(Format compressType, string sourcePath, string destinationPath, bool includeRootDirectory, Encoding encoding)
        => Compress(compressType, sourcePath, destinationPath, includeRootDirectory, encoding, password: null);

    /// <summary>Creates an archive from <paramref name="sourcePath"/>, optionally encrypted with <paramref name="password"/>.</summary>
    /// <remarks>The password is honored only for formats with encrypted-write capability (ZIP/7Z).</remarks>
    public static void Compress(Format compressType, string sourcePath, string destinationPath, bool includeRootDirectory, Encoding encoding, string? password)
    {
        var strategy = GetCompressionStrategy(compressType);
        strategy.Compress(sourcePath, destinationPath, includeRootDirectory, encoding, password);
    }

    /// <summary>Extracts <paramref name="archivePath"/> without a password.</summary>
    public static void Decompress(Format compressType, string archivePath, string destinationPath, Encoding encoding)
        => Decompress(compressType, archivePath, destinationPath, encoding, password: null);

    /// <summary>Extracts <paramref name="archivePath"/> using <paramref name="password"/> when the format supports encryption.</summary>
    /// <remarks>The password is ignored for non-encryptable formats (requirement: 不支持密码的压缩格式可跳过).</remarks>
    public static void Decompress(Format compressType, string archivePath, string destinationPath, Encoding encoding, string? password)
    {
        var strategy = GetCompressionStrategy(compressType);
        strategy.Decompress(archivePath, destinationPath, encoding, password);
    }

    private static ICompressionStrategy GetCompressionStrategy(Format compressType) => compressType switch
    {
        Format.Zip => new GeneralZipCompressionStrategy(Format.Zip),
        Format.SevenZip => new GeneralZipCompressionStrategy(Format.SevenZip),
        Format.Rar => new GeneralZipCompressionStrategy(Format.Rar),
        Format.Tar => new GeneralZipCompressionStrategy(Format.Tar),
        Format.TarGz => new GeneralZipCompressionStrategy(Format.TarGz),
        Format.TarBz2 => new GeneralZipCompressionStrategy(Format.TarBz2),
        Format.GZip => new GeneralZipCompressionStrategy(Format.GZip),
        Format.BZip2 => new GeneralZipCompressionStrategy(Format.BZip2),
        Format.Xz => new GeneralZipCompressionStrategy(Format.Xz),
        Format.Zstd => new GeneralZipCompressionStrategy(Format.Zstd),
        Format.Lz4 => new GeneralZipCompressionStrategy(Format.Lz4),
        Format.Brotli => new GeneralZipCompressionStrategy(Format.Brotli),
        Format.Cpio => new GeneralZipCompressionStrategy(Format.Cpio),
        Format.Iso => new GeneralZipCompressionStrategy(Format.Iso),
        Format.Cab => new GeneralZipCompressionStrategy(Format.Cab),
        _ => throw new ArgumentException("Compression format is not supported!")
    };
}
