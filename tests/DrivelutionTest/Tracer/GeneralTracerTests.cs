using GeneralUpdate.Drivelution;
using Microsoft.Extensions.Logging;

namespace DrivelutionTest.Tracer;

/// <summary>
/// The trace state is global: these tests run apart from everything else.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GeneralTracerCollection
{
    public const string Name = "GeneralTracer (global trace state)";
}

/// <summary>
/// The external logger receives every trace message — also while the built-in listeners are
/// turned off, which is what an application that only wants that logger relies on.
/// </summary>
[Collection(GeneralTracerCollection.Name)]
public class GeneralTracerTests
{
    private const string Marker = "marker-7f3a9c";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExternalLogger_ReceivesEveryLevel_WhetherOrNotTheBuiltInListenersAreOn(bool builtInOn)
    {
        var logger = new RecordingLogger();
        var wasEnabled = GeneralTracer.IsTracingEnabled();
        try
        {
            GeneralTracer.SetExternalLogger(logger);
            GeneralTracer.SetTracingEnabled(builtInOn);

            GeneralTracer.Info("info " + Marker);
            GeneralTracer.Warn("warn " + Marker);
            GeneralTracer.Error("error " + Marker);

            Assert.Equal(builtInOn, GeneralTracer.IsTracingEnabled());
            Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Information && entry.Message.EndsWith("info " + Marker));
            Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.EndsWith("warn " + Marker));
            Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error && entry.Message.EndsWith("error " + Marker));
        }
        finally
        {
            GeneralTracer.SetTracingEnabled(wasEnabled);
            GeneralTracer.SetExternalLogger(null);
        }
    }

    [Fact]
    public void ExternalLogger_ThatThrows_DoesNotBreakTheCaller()
    {
        try
        {
            GeneralTracer.SetExternalLogger(new ThrowingLogger());

            Assert.Null(Record.Exception(() => GeneralTracer.Info("must not throw")));
        }
        finally
        {
            GeneralTracer.SetExternalLogger(null);
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => false;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => throw new InvalidOperationException("the logger is unavailable");
    }
}
