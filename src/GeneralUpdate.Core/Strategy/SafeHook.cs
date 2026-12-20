using System;
using System.Threading.Tasks;

namespace GeneralUpdate.Core.Strategy;

/// <summary>
/// Shared "safe hook" execution for the role strategies. A throwing hook must never
/// abort the update flow, but it must not be silent either: failures are logged with
/// the full stack and dispatched as <see cref="GeneralUpdate.Core.Event.ExceptionEventArgs"/>
/// so hosts can detect a broken hook instead of mistaking it for an intentional cancellation.
/// </summary>
internal static class SafeHook
{
    /// <summary>
    /// Runs a boolean hook. Returns <c>false</c> when the hook returned <c>false</c> or
    /// threw — both cancel the flow; the difference is observable through the dispatched
    /// exception event and the error-level trace with the full stack.
    /// </summary>
    public static async Task<bool> RunBoolAsync(object sender, string component, string hookName, Func<Task<bool>> hook)
    {
        try { return await hook().ConfigureAwait(false); }
        catch (Exception ex)
        {
            GeneralTracer.Error($"{component}: {hookName} hook threw; the update treats this as a cancellation.", ex);
            Event.EventManager.Instance.Dispatch(sender, new Event.ExceptionEventArgs(ex, ex.Message));
            return false;
        }
    }

    /// <summary>Runs a void hook. Exceptions are logged (full stack) and dispatched; the flow continues.</summary>
    public static async Task RunAsync(object sender, string component, string hookName, Func<Task> hook)
    {
        try { await hook().ConfigureAwait(false); }
        catch (Exception ex)
        {
            GeneralTracer.Error($"{component}: {hookName} hook threw; continuing the update flow.", ex);
            Event.EventManager.Instance.Dispatch(sender, new Event.ExceptionEventArgs(ex, ex.Message));
        }
    }
}
