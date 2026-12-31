using GeneralUpdate.Core.Event;
using GeneralUpdate.Core.Strategy;

namespace CoreTest.Strategy;

/// <summary>
///     SafeHook must turn a throwing hook into an observable cancellation (or a logged
///     continuation) without ever aborting the update flow — and without being silent.
/// </summary>
[Collection("NonParallel_EventManager")]
public class SafeHookTests : IDisposable
{
    [Fact]
    public async Task Boolean_hook_that_throws_cancels_and_dispatches_the_exception()
    {
        ExceptionEventArgs? dispatched = null;
        EventManager.Instance.AddListener<ExceptionEventArgs>((_, args) => dispatched = args);
        var failure = new InvalidOperationException("hook exploded");

        var result = await SafeHook.RunBoolAsync(this, "TestComponent", "OnBeforeUpdate",
            () => throw failure);

        Assert.False(result, "A throwing hook must cancel the flow.");
        Assert.NotNull(dispatched);
        Assert.Same(failure, dispatched!.Exception);
        Assert.Equal("hook exploded", dispatched.Message);
    }

    [Fact]
    public async Task Boolean_hook_false_result_cancels_without_dispatching()
    {
        ExceptionEventArgs? dispatched = null;
        EventManager.Instance.AddListener<ExceptionEventArgs>((_, args) => dispatched = args);

        var result = await SafeHook.RunBoolAsync(this, "TestComponent", "OnBeforeUpdate",
            () => Task.FromResult(false));

        Assert.False(result);
        Assert.Null(dispatched);
    }

    [Fact]
    public async Task Boolean_hook_true_result_passes_through()
    {
        var result = await SafeHook.RunBoolAsync(this, "TestComponent", "OnBeforeUpdate",
            () => Task.FromResult(true));
        Assert.True(result);
    }

    [Fact]
    public async Task Void_hook_that_throws_continues_but_dispatches()
    {
        ExceptionEventArgs? dispatched = null;
        EventManager.Instance.AddListener<ExceptionEventArgs>((_, args) => dispatched = args);
        var failure = new ApplicationException("after-update hook failed");

        await SafeHook.RunAsync(this, "TestComponent", "OnAfterUpdate",
            () => throw failure);

        Assert.NotNull(dispatched);
        Assert.Same(failure, dispatched!.Exception);
    }

    [Fact]
    public async Task Void_hook_completes_silently_when_healthy()
    {
        ExceptionEventArgs? dispatched = null;
        EventManager.Instance.AddListener<ExceptionEventArgs>((_, args) => dispatched = args);
        var executed = false;

        await SafeHook.RunAsync(this, "TestComponent", "OnDownloadCompleted",
            () => { executed = true; return Task.CompletedTask; });

        Assert.True(executed);
        Assert.Null(dispatched);
    }

    public void Dispose() => EventManager.Instance.Clear();
}
