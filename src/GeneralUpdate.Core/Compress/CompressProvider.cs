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

    /// <summary>
    /// Replaceable strategy factory — the injection point for custom formats. Assign a
    /// delegate that returns an <see cref="ICompressionStrategy"/> for the requested
    /// <see cref="Format"/>; return <c>null</c> to fall back to the GeneralZip-backed
    /// default. Follows the same process-wide configuration model as
    /// <c>HttpClientProvider.SetSslValidationPolicy</c>: set it once during host startup.
    /// </summary>
    public static Func<Format, ICompressionStrategy?>? CustomStrategyFactory { get; set; }

    private static ICompressionStrategy GetCompressionStrategy(Format compressType)
    {
        var custom = CustomStrategyFactory?.Invoke(compressType);
        if (custom != null) return custom;
        if (!Enum.IsDefined(typeof(Format), compressType))
            throw new ArgumentException($"Compression format is not supported: {compressType}");
        return new GeneralZipCompressionStrategy(compressType);
    }
}
