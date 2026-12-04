using System.Diagnostics;
using Microsoft.Extensions.Logging;
using GeneralUpdate.Extension;

namespace ExtensionTest;

/// <summary>
/// Tests for the pluggable tracing pipeline (ITraceSink / ILoggerFactory).
/// GeneralTracer is process-global: tests here always restore the default listeners in finally.
/// </summary>
public class GeneralTracerSinkTests
{
    private sealed class CollectingSink : GeneralTracer.ITraceSink
    {
        public readonly List<(TraceLevel Level, string Message, Exception? Exception)> Entries = new();

        public void Write(TraceLevel level, string message, Exception? exception)
        {
            lock (Entries)
            {
                Entries.Add((level, message, exception));
            }
        }
    }

    [Fact]
    public void Configure_ITraceSink_输出路由到sink()
    {
        var sink = new CollectingSink();
        try
        {
            GeneralTracer.Configure(sink);
            GeneralTracer.Info("sink-test-message-info");
            GeneralTracer.Error("sink-test-message-error", new InvalidOperationException("boom"));

            lock (sink.Entries)
            {
                Assert.Contains(sink.Entries, e => e.Message.Contains("sink-test-message-info") && e.Level == TraceLevel.Info);
                Assert.Contains(sink.Entries, e => e.Message.Contains("sink-test-message-error") && e.Exception != null);
            }
        }
        finally
        {
            GeneralTracer.ResetToDefaultListeners();
        }
    }

    [Fact]
    public void Configure_ILoggerFactory_输出路由到ILogger()
    {
        var sink = new CollectingSink();
        using var factory = new TestLoggerFactory(sink);

        try
        {
            GeneralTracer.Configure(factory);
            GeneralTracer.Warn("sink-test-message-warning");

            lock (sink.Entries)
            {
                Assert.Contains(sink.Entries, e => e.Message.Contains("sink-test-message-warning"));
            }
        }
        finally
        {
            GeneralTracer.ResetToDefaultListeners();
        }
    }

    private sealed class TestLoggerFactory : ILoggerFactory
    {
        private readonly CollectingSink _sink;
        public TestLoggerFactory(CollectingSink sink) => _sink = sink;

        public ILogger CreateLogger(string categoryName) => new ForwardingLogger(_sink);

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }

    private sealed class ForwardingLogger : ILogger
    {
        private readonly CollectingSink _sink;
        public ForwardingLogger(CollectingSink sink) => _sink = sink;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var level = logLevel switch
            {
                LogLevel.Trace or LogLevel.Debug => TraceLevel.Verbose,
                LogLevel.Information => TraceLevel.Info,
                LogLevel.Warning => TraceLevel.Warning,
                _ => TraceLevel.Error
            };
            _sink.Write(level, formatter(state, exception), exception);
        }
    }
}
