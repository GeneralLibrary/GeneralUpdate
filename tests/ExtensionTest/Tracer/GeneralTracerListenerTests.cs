using GeneralUpdate.Extension.Catalog;
using GeneralUpdate.Extension.Common.Enums;
using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Download;
using GeneralUpdate.Extension;
using Newtonsoft.Json;

namespace ExtensionTest.Tracer;

/// <summary>
/// The trace state is global: these tests run apart from everything else.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ExtensionTracerCollection
{
    public const string Name = "ExtensionTracer (global trace state)";
}

/// <summary>
/// The listener switches of <see cref="GeneralTracer"/> do what they say: a listener that was
/// installed before the switch cannot keep writing, and re-enabling restores it.
/// </summary>
[Collection(ExtensionTracerCollection.Name)]
public class GeneralTracerListenerTests : IDisposable
{
    public GeneralTracerListenerTests()
    {
        // Whatever another test left behind: the defaults, with a cleared log file.
        GeneralTracer.EnableFileLogging = false;
        GeneralTracer.EnableConsoleListener = true;
        GeneralTracer.ResetToDefaultListeners();
    }

    public void Dispose()
    {
        GeneralTracer.EnableFileLogging = false;
        GeneralTracer.EnableConsoleListener = true;
        GeneralTracer.ResetToDefaultListeners();
    }

    [Fact]
    public void EnableFileLogging_off_DetachesAnExistingListener()
    {
        // The static constructor installs the file listener before any switch can run, so the
        // setter has to do the detaching.
        GeneralTracer.EnableFileLogging = true;
        GeneralTracer.Info("listener warming " + Guid.NewGuid().ToString("N"));
        Assert.NotNull(System.Diagnostics.Trace.Listeners["GeneralUpdate.Extension.File"]);

        GeneralTracer.EnableFileLogging = false;

        Assert.Null(System.Diagnostics.Trace.Listeners["GeneralUpdate.Extension.File"]);
    }

    [Fact]
    public void EnableFileLogging_off_BeforeTheFirstMessage_NoLogFileIsRequired()
    {
        // Deferred setup: the opt-out must not need a writable Logs directory first.
        GeneralTracer.EnableFileLogging = false;

        GeneralTracer.Info("not written anywhere " + Guid.NewGuid().ToString("N"));

        Assert.Null(System.Diagnostics.Trace.Listeners["GeneralUpdate.Extension.File"]);
    }

    [Fact]
    public void EnableConsoleListener_off_RemovesTheOwnedListener_Reenable_RestoresIt()
    {
        GeneralTracer.EnableConsoleListener = true;
        Assert.NotNull(System.Diagnostics.Trace.Listeners["GeneralUpdate.Extension.Console"]);

        GeneralTracer.EnableConsoleListener = false;
        Assert.Null(System.Diagnostics.Trace.Listeners["GeneralUpdate.Extension.Console"]);

        GeneralTracer.EnableConsoleListener = true;
        Assert.NotNull(System.Diagnostics.Trace.Listeners["GeneralUpdate.Extension.Console"]);
    }

    [Fact]
    public void SetTracingEnabled_LeavesTheHostListenersAlone()
    {
        // A host listener this library does not own keeps its own filter — disabling library
        // tracing must not mute host events, and re-enabling must not clear their severity.
        var hostFilter = new System.Diagnostics.EventTypeFilter(System.Diagnostics.SourceLevels.Warning);
        var hostListener = new System.Diagnostics.TextWriterTraceListener(TextWriter.Null) { Name = "Host.Own", Filter = hostFilter };
        System.Diagnostics.Trace.Listeners.Add(hostListener);
        try
        {
            GeneralTracer.SetTracingEnabled(false);
            Assert.Same(hostFilter, System.Diagnostics.Trace.Listeners["Host.Own"].Filter);

            GeneralTracer.SetTracingEnabled(true);
            Assert.Same(hostFilter, System.Diagnostics.Trace.Listeners["Host.Own"].Filter);
        }
        finally
        {
            System.Diagnostics.Trace.Listeners.Remove(hostListener);
        }
    }

    [Fact]
    public void ResetToDefaultListeners_RepeatedCalls_DoNotStackListeners()
    {
        GeneralTracer.ResetToDefaultListeners();
        var afterFirst = CountOwned();
        Assert.True(afterFirst >= 1);

        GeneralTracer.ResetToDefaultListeners();
        GeneralTracer.ResetToDefaultListeners();

        Assert.Equal(afterFirst, CountOwned());

        static int CountOwned() =>
            System.Diagnostics.Trace.Listeners.Cast<System.Diagnostics.TraceListener>()
                .Count(l => l.Name != null && l.Name.StartsWith("GeneralUpdate.Extension", StringComparison.Ordinal));
    }
}
