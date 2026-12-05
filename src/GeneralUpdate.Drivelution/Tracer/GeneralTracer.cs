using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace GeneralUpdate.Drivelution;

public static class GeneralTracer
{
    private static readonly object _lockObj = new();
    private static bool _isTracingEnabled;
    private static string _currentLogDate;
    private static TextTraceListener _fileListener;
  
    static GeneralTracer()
    {
        Trace.Listeners.Clear();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Trace.Listeners.Add(new WindowsOutputDebugListener());
        }

        Trace.Listeners.Add(new TextWriterTraceListener(Console.Out) { Name = "ConsoleListener" });
        
        InitializeFileListener();

        if (Debugger.IsAttached)
            Trace.Listeners.Add(new DefaultTraceListener());

        Trace.AutoFlush = true;
        _isTracingEnabled = true;
    }
    
    private static void InitializeFileListener()
    {
        lock (_lockObj)
        {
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
            _fileListener = new TextTraceListener(logFileName);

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
        var fullMessage = $"{message}{Environment.NewLine} Exception Details: {ex}";
        WriteTraceMessage(TraceLevel.Error, fullMessage);
    }

    public static void Fatal(string message, Exception ex)
    {
        var fullMessage = $"{message}{Environment.NewLine} Exception Details: {ex}";
        WriteTraceMessage(TraceLevel.Off, fullMessage);
    }

    /// <summary>
    /// Turns the built-in trace listeners (console, log file, debugger output) on or off.
    /// A logger set through <see cref="SetExternalLogger"/> keeps receiving every message either
    /// way, which is what an application that only wants that logger relies on.
    /// </summary>
    public static void SetTracingEnabled(bool enabled)
    {
        lock (_lockObj)
        {
            Trace.AutoFlush = enabled;
            _isTracingEnabled = enabled;
            foreach (TraceListener listener in Trace.Listeners)
            {
                listener.Filter = enabled ? null : new EventTypeFilter(SourceLevels.Off);
            }
        }
    }

    private static Microsoft.Extensions.Logging.ILogger? _externalLogger;

    private static Microsoft.Extensions.Logging.ILogger? GetExternalLogger()
    {
        lock (_lockObj)
        {
            return _externalLogger;
        }
    }

    /// <summary>
    /// 桥接到 Microsoft.Extensions.Logging：设置后所有跟踪消息会同时写入该 ILogger
    /// （内置的 Console/文件监听不受影响，可用 <see cref="SetTracingEnabled"/>（false）关闭）。
    /// Bridges to Microsoft.Extensions.Logging: once set, all trace messages are also written to
    /// this ILogger (built-in console/file listeners are unaffected; disable them via SetTracingEnabled(false)).
    /// </summary>
    public static void SetExternalLogger(Microsoft.Extensions.Logging.ILogger? logger)
    {
        lock (_lockObj)
        {
            _externalLogger = logger;
        }
    }

    public static bool IsTracingEnabled()
    {
        lock (_lockObj)
        {
            return _isTracingEnabled;
        }
    }

    private static void WriteTraceMessage(TraceLevel level, string message)
    {
        // Turning the built-in listeners off is how an application keeps the console and the log
        // file quiet; the external logger is not one of them and is written to regardless.
        var traceEnabled = IsTracingEnabled();
        if (!traceEnabled && GetExternalLogger() is null)
            return;

        if (traceEnabled)
            InitializeFileListener();

        var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        var levelName = GetLevelName(level);
        var fullMessage = string.Empty;

        try
        {
            var stackFrame = new StackFrame(2, true);
            var method = stackFrame.GetMethod();
            var className = method.DeclaringType?.Name ?? "UnknownType";
            var methodName = method.Name;
            var lineNumber = stackFrame.GetFileLineNumber();
            var lineInfo = lineNumber > 0 ? $"Line {lineNumber}" : "Line N/A (Line numbers may not be displayed in Release mode)";
            fullMessage = $"[{timestamp}] [{levelName}] {className}.{methodName} ({lineInfo}): {message}";
        }
        catch
        {
            fullMessage = $"[{timestamp}] [{levelName}] : {message}";
        }

        if (traceEnabled)
        {
            Trace.WriteLine(fullMessage);
        }

        WriteToExternalLogger(level, fullMessage);
    }

    private static void WriteToExternalLogger(TraceLevel level, string fullMessage)
    {
        var logger = GetExternalLogger();

        if (logger is null)
            return;

        try
        {
            logger.Log(level switch
            {
                TraceLevel.Verbose => LogLevel.Debug,
                TraceLevel.Info => LogLevel.Information,
                TraceLevel.Warning => LogLevel.Warning,
                TraceLevel.Error => LogLevel.Error,
                TraceLevel.Off => LogLevel.Critical,
                _ => LogLevel.Information
            }, fullMessage);
        }
        catch
        {
            // Logging must never break the driver update flow.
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

                Trace.Listeners.Clear();
            }
        }
        catch
        {
            // ignored
        }
    }
}