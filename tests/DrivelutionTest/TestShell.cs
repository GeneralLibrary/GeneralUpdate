using System.Globalization;

namespace DrivelutionTest;

/// <summary>
/// The command interpreter every CI runner has built in, so that tests which need a real process
/// (an exit code, some output, a command that keeps running) behave the same on Windows and on
/// Unix: <c>cmd.exe</c> on Windows, <c>/bin/sh -c</c> elsewhere.
/// </summary>
internal static class TestShell
{
    /// <summary>
    /// The interpreter's file name, for <c>RunAsync(TestShell.FileName, ...)</c>.
    /// </summary>
    public static string FileName { get; } = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";

    /// <summary>
    /// Arguments of a command that exits with <paramref name="code"/>.
    /// </summary>
    public static string[] Exit(int code) => Run($"exit {code}");

    /// <summary>
    /// Arguments of a command that prints <paramref name="text"/> — one word, nothing the shell
    /// would interpret.
    /// </summary>
    public static string[] Echo(string text) => Run($"echo {text}");

    /// <summary>
    /// Arguments of a command that prints the file <paramref name="fileName"/> (relative to the
    /// current directory — the command line stays free of quotes, which cmd.exe mangles), then
    /// <paramref name="lastLine"/>, and exits at once.
    /// </summary>
    public static string[] PrintFileThen(string fileName, string lastLine) => Run(OperatingSystem.IsWindows()
        ? $"type {fileName} & echo {lastLine}"
        : $"cat {fileName}; echo {lastLine}");

    /// <summary>
    /// Arguments of a command that stays quiet for roughly <paramref name="delay"/> (whole
    /// seconds), then prints <paramref name="text"/> and exits immediately — the output is the
    /// last thing it does.
    /// </summary>
    public static string[] EchoJustBeforeExit(int delaySeconds, string text) => Run(OperatingSystem.IsWindows()
        ? $"ping -n {delaySeconds + 1} 127.0.0.1 > nul & echo {text}"
        : $"sleep {delaySeconds.ToString(CultureInfo.InvariantCulture)}; echo {text}");

    /// <summary>
    /// Arguments of a command that stays alive for about <paramref name="seconds"/> seconds and
    /// exits successfully.
    /// </summary>
    public static string[] Sleep(int seconds) => Run(OperatingSystem.IsWindows()
        ? $"ping -n {seconds + 1} 127.0.0.1 > nul"
        : $"sleep {seconds.ToString(CultureInfo.InvariantCulture)}");

    /// <summary>
    /// Arguments that make the interpreter run <paramref name="command"/>.
    /// </summary>
    public static string[] Run(string command) => new[] { OperatingSystem.IsWindows() ? "/c" : "-c", command };
}
