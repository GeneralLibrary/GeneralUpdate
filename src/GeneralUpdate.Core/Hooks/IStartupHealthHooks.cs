using System.Threading.Tasks;

namespace GeneralUpdate.Core.Hooks;

/// <summary>
/// Startup self-check hooks run by the newly updated application before its health is
/// confirmed. When registered, the hook result decides commit versus rollback of the
/// pending update; without hooks the update is confirmed automatically after the
/// application survives a short grace period, or when the host calls
/// <c>GeneralUpdateBootstrap.ConfirmHealthy()</c> explicitly.
/// </summary>
public interface IStartupHealthHooks
{
    /// <summary>
    /// Runs application-owned readiness checks after an update. Return <c>true</c> to
    /// commit the update; return <c>false</c> (or throw) to roll back to the pre-update snapshot.
    /// </summary>
    Task<bool> OnStartupSelfCheckAsync(HookContext ctx);
}

/// <summary>Default no-op startup self-check: always healthy.</summary>
public class NoOpStartupHealthHooks : IStartupHealthHooks
{
    public Task<bool> OnStartupSelfCheckAsync(HookContext ctx) => Task.FromResult(true);
}
