using System;

namespace GeneralUpdate.Differential
{
    /// <summary>
    /// Thrown after a patch has been applied when the produced file's SHA256 does not match the
    /// target hash recorded in the patch footer. The produced file is deleted before the exception
    /// is raised; the original base file is never touched.
    /// </summary>
    public sealed class PatchVerificationException : PatchException
    {
        /// <summary>
        /// Initialises a new instance with the expected (patch-recorded) and actual (produced file)
        /// SHA256 hashes in lowercase hexadecimal.
        /// </summary>
        public PatchVerificationException(string message, string expectedOutputHash, string actualOutputHash)
            : base(message)
        {
            ExpectedOutputHash = expectedOutputHash;
            ActualOutputHash = actualOutputHash;
        }

        /// <summary>Gets the SHA256 hash of the file the patch should produce (hex).</summary>
        public string ExpectedOutputHash { get; }

        /// <summary>Gets the SHA256 hash of the file the patch actually produced (hex).</summary>
        public string ActualOutputHash { get; }
    }
}
