namespace GeneralUpdate.Core.StartupHealth;

/// <summary>
/// Lifecycle phase of a Core-managed update attempt. Phases advance strictly forward;
/// <see cref="Committed"/> and <see cref="RolledBack"/> are terminal, and <see cref="Failed"/>
/// aborts an attempt before anything was installed.
/// </summary>
public enum UpdateAttemptPhase
{
    /// <summary>A legacy (v1/v2) journal record, or an attempt that has not started downloading yet.</summary>
    NotStarted = 0,

    /// <summary>Packages are being downloaded into the attempt's package directory.</summary>
    Downloading = 1,

    /// <summary>Packages verified and the pre-update snapshot is bound; waiting for the install trigger.</summary>
    Ready = 2,

    /// <summary>The install was claimed; the updater process owns applying the packages.</summary>
    Installing = 3,

    /// <summary>Packages were applied and the new version is starting; health confirmation pending.</summary>
    Verifying = 4,

    /// <summary>The new version confirmed healthy. Terminal.</summary>
    Committed = 5,

    /// <summary>The pre-update snapshot was restored. Terminal.</summary>
    RolledBack = 6,

    /// <summary>The attempt aborted before anything was installed (download or verification failure). Terminal.</summary>
    Failed = 7
}
