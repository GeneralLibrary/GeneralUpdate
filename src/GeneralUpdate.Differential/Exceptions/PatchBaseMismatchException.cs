using System;

namespace GeneralUpdate.Differential
{
    /// <summary>
    /// Thrown before a patch is applied when the local base file's SHA256 does not match the base
    /// hash recorded in the patch footer. Applying the patch would silently produce a corrupt file.
    /// </summary>
    /// <remarks>
    /// Typical causes: a previous update failed halfway, the file was modified after installation,
    /// or the patch was generated against a different baseline. The usual recovery is to fall back
    /// to downloading the full file.
    /// </remarks>
    public sealed class PatchBaseMismatchException : PatchException
    {
        /// <summary>
        /// Initialises a new instance with the expected (patch-recorded) and actual (local file)
        /// SHA256 hashes in lowercase hexadecimal.
        /// </summary>
        public PatchBaseMismatchException(string message, string expectedBaseHash, string actualBaseHash)
            : base(message)
        {
            ExpectedBaseHash = expectedBaseHash;
            ActualBaseHash = actualBaseHash;
        }

        /// <summary>Gets the SHA256 hash of the base file the patch was generated against (hex).</summary>
        public string ExpectedBaseHash { get; }

        /// <summary>Gets the SHA256 hash of the local base file (hex).</summary>
        public string ActualBaseHash { get; }
    }
}
