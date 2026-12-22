namespace BeagleTerm.Core.Utilities;

/// <summary>
/// The log of whichever process hosts this code: the GUI wires it to <c>DiagnosticLog</c>, the daemon to
/// <c>ServerLog</c>, at startup. Core code that catches a failure it cannot report to a caller writes it here.
/// <para>
/// These notes were <c>Debug.WriteLine</c>: compiled out of every Release build, so a control socket that failed to
/// start or an event handler that threw left no trace in the app a user runs, while a Debug build on Linux and macOS
/// sent each one to syslog. With no sink (a test host, a tool that wires none) a note is dropped.
/// <c>DebugWriteLineInvariantTests</c> fails on a new <c>Debug.Write*</c> or <c>Trace.Write*</c> in <c>src/</c>.
/// </para>
/// </summary>
public static class CoreLog
{
    /// <summary>Receives (category, message). Null: notes are dropped.</summary>
    public static Action<string, string>? Sink { get; set; }

    public static void Note(string category, string message)
    {
        try { Sink?.Invoke(category, message); }
        catch (Exception) { /* a log that throws must not turn a reported failure into a new one */ }
    }
}
