using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GeneralUpdate.Differential.Formats
{
    /// <summary>
    /// SHA256 helpers with target-framework-layered implementations: zero-allocation
    /// <c>SHA256.HashData</c> on net8.0+, allocation-based <c>SHA256.Create()</c> on netstandard2.0.
    /// The public surface is identical across target frameworks.
    /// </summary>
    internal static class HashUtility
    {
        private const int FileCopyBufferSize = 1024 * 1024;

        /// <summary>Computes the SHA256 hash of a fully materialised byte array.</summary>
        internal static byte[] ComputeSha256(byte[] data)
        {
#if NET6_0_OR_GREATER
            return SHA256.HashData(data);
#else
            using var sha256 = SHA256.Create();
            return sha256.ComputeHash(data);
#endif
        }

        /// <summary>
        /// Computes the SHA256 hash of a file with a single streaming pass.
        /// Peak managed memory is one copy buffer (1 MB), independent of file size.
        /// </summary>
        internal static byte[] ComputeFileSha256(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
#if NET6_0_OR_GREATER
            return SHA256.HashData(stream);
#else
            using var sha256 = SHA256.Create();
            return sha256.ComputeHash(stream);
#endif
        }

        /// <summary>Formats a hash as lowercase hexadecimal (for exception messages and logs).</summary>
        internal static string ToHex(byte[] hash)
        {
            var builder = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash)
                builder.Append(b.ToString("x2"));
            return builder.ToString();
        }
    }
}
