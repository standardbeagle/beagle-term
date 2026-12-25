using System.Text.Json;
using BeagleTerm.SessionServer.LiveUpgrade;

namespace BeagleTerm.SessionServer.PtyHost;

/// <summary>
/// What a session server leaves in the PTY host beside each of its terminals, so that the next one can take the
/// terminal over when this one CRASHES (docs/design/live-upgrade.md §10.7). It is the live upgrade's own description
/// of a terminal (<see cref="HandedProcess"/>), written while nothing is wrong instead of at a handover nobody can
/// run any more: its ids, pane, names, token, and the screen as it was at <see cref="HostTerminal.Offset"/>. The
/// host still has the output after that offset, so screen plus replay is the terminal as the user left it.
///
/// <para>
/// Kept in the host and nowhere else: it lives exactly as long as the terminal, is readable only through the host's
/// current-user pipe, and never reaches a disk. Never logged, as the manifest is not: it carries the terminal's tokens.
/// </para>
/// </summary>
internal sealed record CrashNote
{
    internal const int CurrentFormat = 1;

    /// <summary>
    /// A pipes process's note (<see cref="HandedProcess.PipeState"/>). A number of its own, so that a build from before it
    /// does not take a <c>/claude</c> chat over as a terminal with an empty screen: it ends the chat, as it always did.
    /// </summary>
    internal const int PipeFormat = 2;

    public int Format { get; init; } = CurrentFormat;
    /// <summary>The session server that wrote it, and its own lineage (<see cref="SessionServer.PredecessorInstanceIds"/>).</summary>
    public string DaemonInstanceId { get; init; } = "";
    public List<string>? Lineage { get; init; }
    /// <summary>
    /// How many session servers in a row took this terminal over without staying up (<see cref="CrashNotes.StableAfter"/>).
    /// From <see cref="MaxAttempts"/> on it is taken over without its saved screen, so that state which takes a server
    /// down does not do so for ever. It is never ended for the count, which cannot tell it from a terminal whose servers
    /// were killed for starting slowly.
    /// </summary>
    public int Attempts { get; init; }
    /// <summary>The session manager it runs under: rebuilt under the same id.</summary>
    public HandedManager? Manager { get; init; }
    public HandedProcess? Process { get; init; }

    internal const int MaxAttempts = 3;

    public string Write() => JsonSerializer.Serialize(this, HandoverManifest.Json);

    /// <summary>The note, or null when it is not one this build can use (a later format, a truncated or foreign string).</summary>
    public static CrashNote? Read(string text)
    {
        try
        {
            var note = JsonSerializer.Deserialize<CrashNote>(text, HandoverManifest.Json);
            return note is { Process: { Id.Length: > 0, Host: not null }, DaemonInstanceId.Length: > 0 }
                && note.Format == (note.Process.PipeState is null ? CurrentFormat : PipeFormat) ? note : null;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// When a terminal's note is written again (pure, so the rule is tested without a host). The host keeps the last
/// <see cref="RingBytes"/> of output, so a note is good for as long as the output since its offset still fits there:
/// the screen is serialized again well before that, not on every byte. What the terminal IS (its size, name, pane,
/// activity) has no such replay and is written whenever it changes.
/// </summary>
internal static class CrashNotes
{
    /// <summary>The PTY host's ring per session (<c>HostSession.RingBytes</c>).</summary>
    internal const int RingBytes = 1024 * 1024;

    /// <summary>Output since the last note that makes the screen due again: a quarter of the ring, so a burst has the rest.</summary>
    internal const int ScreenEveryBytes = RingBytes / 4;

    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>A session server up this long with the terminals it took over did not go down because of them.</summary>
    internal static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(60);

    /// <param name="written">Offset of the last note's screen, or null when there is none.</param>
    /// <param name="secretsHeld">
    /// This server replaces secret values in what it shows. The host's replay is the raw output, and the next server may
    /// not hold those values yet, so as little as possible is left to replay: any new output makes the screen due.
    /// </param>
    internal static bool ScreenDue(long? written, long offset, bool secretsHeld) =>
        written is not { } w || offset - w >= ScreenEveryBytes || secretsHeld && offset > w;

    /// <summary>Set to <c>off</c> to end a crashed session server's terminals at the next start, as before.</summary>
    internal const string EnvVar = "BEAGLE_CRASH_RECOVERY";

    internal static bool Enabled => Environment.GetEnvironmentVariable(EnvVar)?.Trim().ToLowerInvariant() is not ("off" or "0" or "false");
}
