using System;

namespace GeneralUpdate.Differential
{
    /// <summary>
    /// Base type for all patch format and verification failures raised by this library.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Catching <see cref="PatchException"/> catches every recoverable patch failure:
    /// <see cref="PatchFormatException"/>, <see cref="PatchBaseMismatchException"/> and
    /// <see cref="PatchVerificationException"/>. Callers distinguish the concrete type to choose a
    /// degradation strategy (e.g. fall back to a full-file download on base mismatch).
    /// </para>
    /// <para>
    /// These exceptions are part of the public contract: new members may be added, but existing
    /// exception type names and inheritance must remain stable.
    /// </para>
    /// </remarks>
    public abstract class PatchException : Exception
    {
        /// <summary>Initialises a new instance with a default message.</summary>
        protected PatchException()
        {
        }

        /// <summary>Initialises a new instance with the specified message.</summary>
        protected PatchException(string message)
            : base(message)
        {
        }

        /// <summary>Initialises a new instance with the specified message and inner exception.</summary>
        protected PatchException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
