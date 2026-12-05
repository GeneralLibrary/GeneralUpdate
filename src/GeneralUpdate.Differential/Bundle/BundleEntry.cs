using System;

namespace GeneralUpdate.Differential
{
    /// <summary>
    /// One entry of a GUBUNDLE1 patch bundle: the relative path it updates, where its payload
    /// lives inside the bundle, and the integrity hashes protecting it.
    /// </summary>
    public readonly struct BundleEntry
    {
        internal BundleEntry(BundleReader reader, string relativePath, long offset, long length, byte[] patchHash, byte[] targetHash, bool isRaw)
        {
            Reader = reader;
            RelativePath = relativePath;
            Offset = offset;
            Length = length;
            PatchSha256Hex = ToHex(patchHash);
            TargetSha256Hex = ToHex(targetHash);
            IsRaw = isRaw;
        }

        /// <summary>The reader that produced this entry; <see cref="BundleReader.OpenEntryStream"/> only accepts its own.</summary>
        internal BundleReader? Reader { get; }

        /// <summary>Application-relative path (forward slashes) of the file this entry updates.</summary>
        public string RelativePath { get; }

        /// <summary>Absolute offset of the payload inside the bundle stream.</summary>
        public long Offset { get; }

        /// <summary>Payload length in bytes.</summary>
        public long Length { get; }

        /// <summary>SHA256 of the payload bytes as stored (lowercase hex); protects against transport corruption.</summary>
        public string PatchSha256Hex { get; }

        /// <summary>
        /// SHA256 the updated target file must have after the payload is applied (lowercase hex),
        /// or all zeros for raw entries.
        /// </summary>
        public string TargetSha256Hex { get; }

        /// <summary>True when the payload is a verbatim file copy (new/unknown file), false for a patch.</summary>
        public bool IsRaw { get; }

        private static string ToHex(byte[] hash)
        {
            var builder = new System.Text.StringBuilder(hash.Length * 2);
            foreach (byte b in hash)
                builder.Append(b.ToString("x2"));
            return builder.ToString();
        }
    }
}
