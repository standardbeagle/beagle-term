namespace BeagleTerm.App;

/// <summary>
/// Photino.NET's own logging, which is OFF unless asked for.
///
/// <para>
/// Photino defaults <c>LogVerbosity</c> to 2, and at 1 or more every <c>SendWebMessage</c> runs
/// <c>Console.WriteLine("Photino.NET: \"" + Title + "\".SendWebMessage(" + message + ")")</c>.
/// <see cref="PhotinoTransport"/> sends from inside <c>Invoke</c>, so that line was built and
/// written ON THE UI THREAD for every message the page ever received — every PTY chunk, agent
/// stream line and transcript replay — as two extra full copies of the message and a synchronous
/// console write. In the installed app that console is the hidden one <see cref="HiddenConsole"/>
/// claims, so each write was a round trip to its <c>conhost.exe</c> (measured: 307 CPU-seconds in
/// that conhost over 46 hours, three times the session daemon's total). On a machine at its commit
/// limit, with conhost and our heap paged out, one of those writes waiting on the disk is a window
/// Windows marks "Not Responding" (31.8s logged as <c>attention:request held the read thread</c>,
/// the message that happened to need the UI thread next).
/// </para>
///
/// <para>
/// <c>BEAGLE_PHOTINO_LOG_VERBOSITY</c> (0-3) turns it back on for debugging Photino itself. It costs
/// the UI thread a console write per message, so never leave it set.
/// </para>
/// </summary>
internal static class PhotinoLogging
{
    internal const string VerbosityEnvVar = "BEAGLE_PHOTINO_LOG_VERBOSITY";

    /// <summary>0 unless <paramref name="raw"/> is an integer 0-3; anything else is ignored.</summary>
    internal static int VerbosityFrom(string? raw) =>
        int.TryParse(raw, out var level) && level is >= 0 and <= 3 ? level : 0;

    internal static int Verbosity => VerbosityFrom(Environment.GetEnvironmentVariable(VerbosityEnvVar));
}
