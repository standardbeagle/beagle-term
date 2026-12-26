using System.Management.Automation;
using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer.RemoteTerminals;

/// <summary>
/// The other computer, as <see cref="RemoteTerminalConnection"/> needs it: one session there, in which one request runs at a
/// time. Real: <see cref="WsmanTarget"/>. A request that fails throws, and may have been carried out all the same; each one can
/// therefore be made again without harm.
/// </summary>
internal interface IRemoteTarget : IAsyncDisposable
{
    /// <summary>Output of a terminal: its id and a record (<see cref="RemoteRecord"/>). On any thread, and must not throw.</summary>
    Action<string, string>? Output { set; }

    /// <summary>Whether the session can take a request, as far as is known. A silent connection still says yes.</summary>
    bool IsOpen { get; }

    /// <summary>Opens the session and makes it ready for terminals.</summary>
    Task<RemoteTargetInfo> OpenAsync(CancellationToken ct);

    /// <summary>What the user gave last: used for the next sign-in once the present one was refused (<see cref="RemoteSignIn"/>). False when it is what is used already. From any thread.</summary>
    bool SignInWith(PSCredential? credential);

    /// <summary>Picks the same session up again. False when the other computer no longer has it; throws when it does not answer.</summary>
    Task<bool> ReattachAsync(CancellationToken ct);

    /// <summary>Starts a terminal; the same id again is the same terminal. Gives its process id there.</summary>
    Task<int> StartAsync(string id, string commandLine, string? folder, int cols, int rows, CancellationToken ct);

    /// <summary>Sends output from an offset on, in place of an earlier call's. False when the terminal is not known there.</summary>
    /// <param name="taken">Up to where the reader has taken it: how far ahead is sent counts from there.</param>
    Task<bool> SendFromAsync(string id, long offset, long taken, CancellationToken ct);

    /// <summary>One numbered input. Gives the number of the last one taken, or -1 when the terminal is not known there.</summary>
    Task<long> InputAsync(string id, long number, byte[] data, CancellationToken ct);

    /// <summary>Says that the reader is there and what it has taken. Gives the ids that are not known there.</summary>
    Task<IReadOnlyList<string>> HeardAsync(IReadOnlyList<(string Id, long Taken)> terminals, CancellationToken ct);

    Task ResizeAsync(string id, int cols, int rows, CancellationToken ct);

    /// <summary>Ends a terminal's program; its last output and its end still come.</summary>
    Task KillAsync(string id, CancellationToken ct);

    /// <summary>Ends it and forgets it.</summary>
    Task ForgetAsync(string id, CancellationToken ct);
}

/// <summary>What was found when the session was opened.</summary>
/// <param name="KeptForSeconds">How long the other computer keeps a session it has lost its client of; null when it did not say.</param>
internal sealed record RemoteTargetInfo(string? PsVersion, int? WindowsBuild, int? KeptForSeconds)
{
    public JsonObject ToJson() => new()
    {
        ["psVersion"] = PsVersion,
        ["windowsBuild"] = WindowsBuild,
        ["keptForSeconds"] = KeptForSeconds,
    };
}

/// <summary>A refusal in words for the user: composed by BeagleTerm, never a password in it.</summary>
/// <param name="reason">A <c>PsRemoteFailure</c> or <c>PsRemoteTerminalObstacle</c> name, or one of this class's own.</param>
internal sealed class RemoteTerminalRefusedException(string reason, string message) : Exception(message), BeagleTerm.PtyHost.IRefusalForUser
{
    /// <summary>The computer refused to compile what a terminal needs (policy, or its virus protection).</summary>
    public const string CompileRefused = "CompileRefused";

    /// <summary>Windows PowerShell there would write a compiled helper to a temp folder, and the user has not said yes to that.</summary>
    public const string CompileNotAgreed = "CompileNotAgreed";

    public string Reason { get; } = reason;
}

/// <summary>
/// One record of a terminal's output: <c>&lt;offset&gt; &lt;base64&gt;</c>, <c>gap &lt;first offset still kept&gt;</c> or
/// <c>exit &lt;code&gt; &lt;offset its output ends at&gt;</c>.
/// </summary>
/// <param name="Number">Where the bytes begin, or up to where output is gone, or where it ends.</param>
internal readonly record struct RemoteRecord(RemoteRecord.Kind What, long Number, byte[] Data, int ExitCode = 0)
{
    public enum Kind { Bytes, Gap, Exit }

    public static RemoteRecord Parse(string record)
    {
        var space = record.IndexOf(' ');
        var head = record.AsSpan(0, space);
        var rest = record.AsSpan(space + 1);
        return head switch
        {
            "gap" => new(Kind.Gap, long.Parse(rest), []),
            "exit" => new(Kind.Exit, long.Parse(rest[(rest.IndexOf(' ') + 1)..]), [], int.Parse(rest[..rest.IndexOf(' ')])),
            _ => new(Kind.Bytes, long.Parse(head), Convert.FromBase64String(record[(space + 1)..])),
        };
    }
}
