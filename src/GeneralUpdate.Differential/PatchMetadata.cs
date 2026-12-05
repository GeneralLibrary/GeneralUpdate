using System;
using System.IO;
using GeneralUpdate.Differential.Formats;

namespace GeneralUpdate.Differential
{
    /// <summary>
    /// Read-only view of the integrity metadata embedded in a patch produced by this library:
    /// the compression format byte and the SHA256 hashes of the base and target files recorded
    /// in the footer. Intended for packaging tools and archives that need to inspect a patch
    /// without applying it.
    /// </summary>
    public sealed class PatchMetadata
    {
        private PatchMetadata(byte compressionFormat, string baseSha256Hex, string targetSha256Hex)
        {
            CompressionFormat = compressionFormat;
            BaseSha256Hex = baseSha256Hex;
            TargetSha256Hex = targetSha256Hex;
        }

        /// <summary>Compression format version byte: 0x00 BZip2, 0x01 Deflate, 0x02 Brotli, 0x03 LZMA.</summary>
        public byte CompressionFormat { get; }

        /// <summary>SHA256 of the base (old) file the patch was generated against (lowercase hex).</summary>
        public string BaseSha256Hex { get; }

        /// <summary>SHA256 of the file the patch must produce (lowercase hex).</summary>
        public string TargetSha256Hex { get; }

        /// <summary>
        /// Reads the integrity metadata of a patch. Works for every patch this library writes
        /// (footer-bearing); legacy footer-less patches cannot be inspected and throw.
        /// </summary>
        /// <param name="patchPath">Path to the patch file.</param>
        /// <exception cref="PatchFormatException">Thrown when the patch is corrupt or has no footer.</exception>
        public static PatchMetadata Read(string patchPath)
        {
            if (string.IsNullOrWhiteSpace(patchPath))
                throw new ArgumentNullException(nameof(patchPath));

            using var stream = new FileStream(patchPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var info = PatchFormatDetector.Read(stream);
            if (info.Footer == null)
                throw new PatchFormatException(
                    $"Patch '{patchPath}' has no integrity footer (legacy patch); metadata cannot be read.");

            return new PatchMetadata(
                info.CompressionFormat,
                Formats.HashUtility.ToHex(info.Footer.BaseHash),
                Formats.HashUtility.ToHex(info.Footer.TargetHash));
        }
    }
}
