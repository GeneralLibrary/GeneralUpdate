using System;

namespace GeneralUpdate.Differential
{
    /// <summary>
    /// Thrown when a patch file (or bundle) is structurally corrupt: bad magic, negative lengths,
    /// truncated data, or a compression format this build cannot decode.
    /// </summary>
    public sealed class PatchFormatException : PatchException
    {
        /// <summary>Initialises a new instance with the specified message.</summary>
        public PatchFormatException(string message)
            : base(message)
        {
        }

        /// <summary>Initialises a new instance with the specified message and inner exception.</summary>
        public PatchFormatException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
