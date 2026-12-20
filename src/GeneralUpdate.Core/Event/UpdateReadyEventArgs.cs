using System;

namespace GeneralUpdate.Core.Event;

/// <summary>
/// Raised when an update has been downloaded, verified and staged ("ready to install").
/// </summary>
/// <remarks>
/// <para>
/// Handlers may block (e.g. show a modal dialog asking the user); the scheduler waits for
/// all handlers to return before reading <see cref="InstallNow"/>. The event is raised on a
/// background thread, never on the UI thread — UI frameworks must marshal to their own
/// dispatcher and block until the user answers.
/// </para>
/// <para>
/// Any handler setting <see cref="InstallNow"/> to <c>true</c> triggers an immediate install
/// (launch the updater, then exit the application). When no handler sets it — including when
/// no handler is registered or a handler throws — the update installs when the process exits.
/// </para>
/// </remarks>
public sealed class UpdateReadyEventArgs : EventArgs
{
    public UpdateReadyEventArgs(string targetVersion, bool isForcibly, string? updateLogUrl)
    {
        TargetVersion = targetVersion;
        IsForcibly = isForcibly;
        UpdateLogUrl = updateLogUrl;
    }

    /// <summary>The version this staged update brings the application to.</summary>
    public string TargetVersion { get; }

    /// <summary>Whether the server marked this update as forced.</summary>
    public bool IsForcibly { get; }

    /// <summary>The update log URL configured for this application, when available.</summary>
    public string? UpdateLogUrl { get; }

    private bool _installNow;

    /// <summary>
    /// Set to <c>true</c> by a handler to install immediately; left <c>false</c> (default)
    /// the update installs at process exit. The decision is sticky: once any handler
    /// requested an immediate install, a later handler cannot reset it (all handlers
    /// share the same arguments object and the documented contract is "any handler").
    /// </summary>
    public bool InstallNow
    {
        get => _installNow;
        set { if (value) _installNow = true; }
    }
}
