using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace GeneralUpdate.Extension;

/// <summary>
/// Library-wide tracing facade.
/// </summary>
/// <remarks>
/// By default traces go to DebugOutput/Console/file listeners. Unlike earlier versions this
/// facade <b>no longer clears the host application's own <see cref="Trace.Listeners"/></b> —
/// a library must not mutate global trace configuration it does not own. File logging is
/// opt-out via <see cref="EnableFileLogging"/>, and the whole pipeline can be redirected to
/// any Microsoft.Extensions.Logging setup via <see cref="Configure(ILoggerFactory)"/> or to
/// custom sinks via <see cref="Configure(ITraceSink[])"/>.
/// </remarks>
public static class GeneralTracer
{
    private const string ListenerOwnerTag = "GeneralUpdate.Extension";

    private static readonly object _lockObj = new();
    private static bool _isTracingEnabled;
    private static string? _currentLogDate;
    private static TextTraceListener? _fileListener;

    /// <summary>
    /// Gets or sets whether trace output is forwarded to an <see cref="ITraceSink"/>
    /// registered via <see cref="Configure(ILoggerFactory)"/>/<see cref="Configure(ITraceSink[])"/>
    /// instead of the default <see cref="Trace"/> listeners.
    /// </summary>
    private static ITraceSink[] _sinks = Array.Empty<ITraceSink>();

    /// <summary>
    /// Enable/disable daily log files under {BaseDirectory}/Logs. Default: true
    /// (kept for backward compatibility; turn off in embedded/hosted scenarios where
    /// the library should not write to the output directory).
    /// </summary>
    /// <remarks>
    /// Turning this off also detaches and disposes a log file that was opened before — a
    /// listener that keeps writing after the switch would ignore it. The initial setup is
    /// deferred to the first trace message, so an opt-out never requires a writable Logs
    /// directory in the first place.
    /// </remarks>
    public static bool EnableFileLogging
    {
        get { lock (_lockObj) { return _enableFileLogging; } }
        set
        {
            lock (_lockObj)
            {
                _enableFileLogging = value;
                if (!value && _fileListener != null)
                {
                    Trace.Listeners.Remove(_fileListener);
                    _fileListener.Flush();
                    _fileListener.Close();
                    _fileListener.Dispose();
                    _fileListener = null;
                    _currentLogDate = null;
                }
            }
        }
    }

    private static bool _enableFileLogging = true;

    /// <summary>
    /// Enable/disable the default console trace listener. Default: true.
    /// </summary>
    /// <remarks>
    /// Turning this off removes the console listener this library owns — the static constructor
    /// installs it before the switch can run, so only the setter can honor a later change.
    /// Setting it back re-installs the listener when no sink has taken over the output.
    /// </remarks>
    public static bool EnableConsoleListener
    {
        get { lock (_lockObj) { return _enableConsoleListener; } }
        set
        {
            lock (_lockObj)
            {
                _enableConsoleListener = value;
                var console = FindOwnedListener(ListenerOwnerTag + ".Console");
                if (!value && console != null)
                {
                    Trace.Listeners.Remove(console);
                    console.Dispose();
                }
                else if (value && console == null && _sinks.Length == 0)
                {
                    Trace.Listeners.Add(new TextWriterTraceListener(Console.Out) { Name = ListenerOwnerTag + ".Console" });
                }
            }
        }
    }

    private static bool _enableConsoleListener = true;

    /// <summary>
    /// The library-owned listener with the given name, or null.
    /// </summary>
    private static TraceListener? FindOwnedListener(string name)
    {
        foreach (TraceListener listener in Trace.Listeners)
        {
            if (listener.Name == name)
            {
                return listener;
            }
        }
        return null;
    }

        static GeneralTracer()
        {
            // NOTE: intentionally NOT calling Trace.Listeners.Clear() — that erased the host
            // application's own listeners and made the library incompatible with any host that
            // configures System.Diagnostics tracing itself. Only our own listeners are managed.
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Trace.Listeners.Add(new WindowsOutputDebugListener { Name = ListenerOwnerTag + ".DebugOutput" });
            }

            // File logging is set up lazily (InitializeFileListener from the first trace
            // message): a host that turns EnableFileLogging off before its first call must not
            // need a writable Logs directory at startup.

            if (Debugger.IsAttached)
                Trace.Listeners.Add(new DefaultTraceListener { Name = ListenerOwnerTag + ".Debugger" });

            Trace.AutoFlush = true;
            _isTracingEnabled = true;
        }

    /// <summary>
    /// Route all trace output to the given <see cref="ILoggerFactory"/> (e.g. from the host's
    /// Microsoft.Extensions.Logging pipeline). Replaces the default listeners; the library will
    /// no longer write to Trace, the console, or log files until <see cref="ResetToDefaultListeners"/>
    /// is called.
    /// </summary>
    public static void Configure(ILoggerFactory loggerFactory)
    {
        if (loggerFactory == null) throw new ArgumentNullException(nameof(loggerFactory));
        Configure(new TraceSinkLogger(loggerFactory.CreateLogger("GeneralUpdate.Extension")));
    }

    /// <summary>
    /// Route all trace output to the given sinks. Replaces the default listeners.
    /// </summary>
    public static void Configure(params ITraceSink[] sinks)
    {
        if (sinks == null) throw new ArgumentNullException(nameof(sinks));

        lock (_lockObj)
        {
            _sinks = sinks;
            RemoveOwnedListeners();
            if (_fileListener != null)
            {
                _fileListener.Flush();
                _fileListener.Close();
                _fileListener.Dispose();
                _fileListener = null;
            }
        }
    }

    /// <summary>
    /// Restore the default Trace-based listeners (after a previous <see cref="Configure"/> call).
    /// Listeners this library already owns are removed first, so repeated resets do not stack
    /// up and duplicate every message.
    /// </summary>
    public static void ResetToDefaultListeners()
    {
        lock (_lockObj)
        {
            _sinks = Array.Empty<ITraceSink>();
            RemoveOwnedListeners();

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Trace.Listeners.Add(new WindowsOutputDebugListener { Name = ListenerOwnerTag + ".DebugOutput" });
            }

            if (_enableConsoleListener)
            {
                Trace.Listeners.Add(new TextWriterTraceListener(Console.Out) { Name = ListenerOwnerTag + ".Console" });
            }

            _currentLogDate = null;
            InitializeFileListener();
        }
    }

    /// <summary>
    /// A single trace output destination. Implement this to forward library tracing into any
    /// logging infrastructure (ILogger, Serilog, OpenTelemetry, …).
    /// </summary>
    public interface ITraceSink
    {
        /// <summary>Writes one trace message.</summary>
        /// <param name="level">Trace level (Verbose/Info/Warning/Error/Off=Fatal).</param>
        /// <param name="message">Formatted message including timestamp and caller info.</param>
        /// <param name="exception">Exception when present.</param>
        void Write(TraceLevel level, string message, Exception? exception);
    }

    private sealed class TraceSinkLogger : ITraceSink
    {
        private readonly ILogger _logger;
        public TraceSinkLogger(ILogger logger) => _logger = logger;

        public void Write(TraceLevel level, string message, Exception? exception)
        {
            switch (level)
            {
                case TraceLevel.Verbose:
                    _logger.LogDebug(exception, "{Message}", message);
                    break;
                case TraceLevel.Info:
                    _logger.LogInformation(exception, "{Message}", message);
                    break;
                case TraceLevel.Warning:
                    _logger.LogWarning(exception, "{Message}", message);
                    break;
                case TraceLevel.Error:
                case TraceLevel.Off:
                    _logger.LogError(exception, "{Message}", message);
                    break;
            }
        }
    }

    private static bool HasSinks
    {
        get { lock (_lockObj) { return _sinks.Length > 0; } }
    }

    private static void RemoveOwnedListeners()
    {
        for (var i = Trace.Listeners.Count - 1; i >= 0; i--)
        {
            if (IsOwned(Trace.Listeners[i]))
            {
                Trace.Listeners.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// Whether a listener is one this library installed (its name carries the owner tag, or it
    /// is the current log-file listener, whose name can be edited by a host).
    /// </summary>
    private static bool IsOwned(TraceListener? listener) =>
        listener != null &&
        (ReferenceEquals(listener, _fileListener) ||
         (listener.Name != null && listener.Name.StartsWith(ListenerOwnerTag, StringComparison.Ordinal)));

    private static void InitializeFileListener()
    {
        lock (_lockObj)
        {
            if (!EnableFileLogging)
                return;

            //Ensure that log files are rotated on a daily basis
            var today = DateTime.Now.ToString("yyyy-MM-dd");
            if (today == _currentLogDate && _fileListener != null)
                return;

            if (_fileListener != null)
            {
                Trace.Listeners.Remove(_fileListener);
                _fileListener.Flush();
                _fileListener.Close();
                _fileListener.Dispose();
            }

            var logDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
            Directory.CreateDirectory(logDir);

            var logFileName = Path.Combine(logDir, $"generalupdate-trace {today}.log");
            _fileListener = new TextTraceListener(logFileName) { Name = ListenerOwnerTag + ".File" };

            Trace.Listeners.Add(_fileListener);
            _currentLogDate = today;
        }
    }

    public static void Debug(string message) => WriteTraceMessage(TraceLevel.Verbose, message);

    public static void Info(string message) => WriteTraceMessage(TraceLevel.Info, message);

    public static void Warn(string message) => WriteTraceMessage(TraceLevel.Warning, message);

    public static void Error(string message) => WriteTraceMessage(TraceLevel.Error, message);

    public static void Fatal(string message) => WriteTraceMessage(TraceLevel.Off, message);

    public static void Error(string message, Exception ex)
    {
        WriteTraceMessage(TraceLevel.Error, message, ex);
    }

    public static void Fatal(string message, Exception ex)
    {
        WriteTraceMessage(TraceLevel.Off, message, ex);
    }

    public static void SetTracingEnabled(bool enabled)
    {
        lock (_lockObj)
        {
            Trace.AutoFlush = enabled;
            _isTracingEnabled = enabled;
            if (_sinks.Length == 0)
            {
                // Only the listeners this library owns get their filter switched; a filter on
                // the host's own listener would mute — or unmute — the host's trace output.
                foreach (TraceListener listener in Trace.Listeners)
                {
                    if (IsOwned(listener))
                    {
                        listener.Filter = enabled ? null : new EventTypeFilter(SourceLevels.Off);
                    }
                }
            }
        }
    }

    public static bool IsTracingEnabled()
    {
        lock (_lockObj)
        {
            return _isTracingEnabled;
        }
    }

    private static void WriteTraceMessage(TraceLevel level, string message, Exception? exception = null)
    {
        if (!IsTracingEnabled())
            return;

        var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        var levelName = GetLevelName(level);
        string fullMessage;

        try
        {
            var stackFrame = new StackFrame(2, true);
            var method = stackFrame.GetMethod();
            var className = method?.DeclaringType?.Name ?? "UnknownType";
            var methodName = method?.Name ?? "UnknownMethod";
            var lineNumber = stackFrame.GetFileLineNumber();
            var lineInfo = lineNumber > 0 ? $"Line {lineNumber}" : "Line N/A (Line numbers may not be displayed in Release mode)";
            fullMessage = $"[{timestamp}] [{levelName}] {className}.{methodName} ({lineInfo}): {message}";
        }
        catch
        {
            fullMessage = $"[{timestamp}] [{levelName}] : {message}";
        }

        if (HasSinks)
        {
            ITraceSink[] sinks;
            lock (_lockObj)
            {
                sinks = _sinks;
            }

            foreach (var sink in sinks)
            {
                try
                {
                    sink.Write(level, fullMessage, exception);
                }
                catch
                {
                    // A failing sink must never break library code paths.
                }
            }
            return;
        }

        if (EnableFileLogging)
        {
            // Ensure a file listener exists for today before writing (date rotation). The
            // first message pays for the setup, so an opt-out before it never touches disk.
            InitializeFileListener();
        }

        if (exception != null)
        {
            fullMessage = $"{fullMessage}{Environment.NewLine} Exception Details: {exception}";
        }

        Trace.WriteLine(fullMessage);
    }

    /// <summary>
    /// Flushes and closes the log file when file logging is on, so a test or host that disables
    /// it can delete the directory afterwards; off — there is no file to close.
    /// </summary>
    public static void FlushLogFile()
    {
        lock (_lockObj)
        {
            if (_fileListener == null)
                return;

            _fileListener.Flush();
            _fileListener.Close();
            _fileListener.Dispose();
            _fileListener = null;
            _currentLogDate = null;
        }
    }

    private static string GetLevelName(TraceLevel level) => level switch
    {
        TraceLevel.Verbose => "DEBUG",
        TraceLevel.Info => "INFO",
        TraceLevel.Warning => "WARN",
        TraceLevel.Error => "ERROR",
        TraceLevel.Off => "FATAL",
        _ => "UNKNOWN"
    };

    public static void Dispose()
    {
        try
        {
            lock (_lockObj)
            {
                if (_fileListener is not null)
                {
                    _fileListener.Flush();
                    _fileListener.Close();
                    _fileListener.Dispose();
                    _fileListener = null;
                }

                RemoveOwnedListeners();
            }
        }
        catch
        {
            // ignored
        }
    }
}
