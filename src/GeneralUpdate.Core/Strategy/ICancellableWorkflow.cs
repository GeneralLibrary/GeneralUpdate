using System.Threading;

namespace GeneralUpdate.Core.Strategy;

/// <summary>
/// Implemented by update workflows that accept an external cancellation token
/// (version checks, downloads, multi-version apply loops). Kept internal so the
/// public <see cref="IStrategy"/> contract stays unchanged for custom strategies.
/// </summary>
internal interface ICancellableWorkflow
{
    /// <summary>Cancellation token observed by long-running update steps.</summary>
    CancellationToken CancellationToken { get; set; }
}
