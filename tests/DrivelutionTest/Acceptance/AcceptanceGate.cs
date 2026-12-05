using System.Security.Principal;

namespace DrivelutionTest.Acceptance;

/// <summary>
/// The switch of the driver-store acceptance tests. They install and delete packages in the real
/// driver store, so they run only when everything they need is in place; otherwise they are
/// reported as skipped, with the reason, instead of passing without having done anything.
/// <c>scripts/acceptance/run-windows-acceptance.ps1</c> arms them.
/// </summary>
internal static class AcceptanceGate
{
    /// <summary>
    /// Why the acceptance tests must not run here; null when they may.
    /// </summary>
    public static string? SkipReason { get; } = EvaluateSkipReason();

    /// <summary>
    /// The INF of the test package; meaningful once the gate is armed.
    /// </summary>
    public static string InfPath =>
        Path.GetFullPath(Environment.GetEnvironmentVariable("DRIVELUTION_ACCEPTANCE_INF")!);

    private static string? EvaluateSkipReason()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "Installs packages into the Windows driver store; runs on Windows only.";
        }

        if (Environment.GetEnvironmentVariable("DRIVELUTION_ACCEPTANCE") != "1")
        {
            return "Destructive: set DRIVELUTION_ACCEPTANCE=1 on a disposable machine to run " +
                   "(scripts/acceptance/run-windows-acceptance.ps1 does it).";
        }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DRIVELUTION_ACCEPTANCE_INF")))
        {
            return "Needs a test driver package: DRIVELUTION_ACCEPTANCE_INF must point to its INF.";
        }

        if (!IsElevated())
        {
            return "Needs an elevated (administrator) process.";
        }

        return null;
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// A driver-store acceptance test. It is reported as skipped — with the reason — unless
/// <see cref="AcceptanceGate"/> is armed, so that a run which could not perform its installs
/// never looks like a passed gate.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class WindowsAcceptanceFactAttribute : FactAttribute
{
    public WindowsAcceptanceFactAttribute()
    {
        if (AcceptanceGate.SkipReason is { } reason)
        {
            Skip = reason;
        }
    }
}
