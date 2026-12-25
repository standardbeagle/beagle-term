using System.Text.Json;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The terminal a post or surface says it is about (<c>terminal</c>), and the one an <c>open-terminal:</c> button goes to: a
/// pane (<c>%N</c>, this host's), a process id, or a name, of any host a window told this daemon about. Turned into a process
/// id once, when it is posted, so a poster that names nothing hears it then, and not the user when they press.
/// </summary>
internal static class TerminalReference
{
    /// <summary>The effect of a button that goes to a terminal; the window performs it.</summary>
    internal const string Effect = "open-terminal:";

    internal const int MaxChars = 256;

    /// <summary>What a reference names, or why it names nothing: a message for the poster and a reason for its program.</summary>
    internal sealed record Answer(PostTerminal? Terminal, string? Error = null, string? Reason = null)
    {
        internal static Answer Unknown(string who) => new(null,
            $"No running terminal is called '{who}' here: name it by its pane (%N, on this host), its process id or its name", "no-terminal");

        internal static Answer Ambiguous(string who) => new(null,
            $"More than one terminal is called '{who}': name it by its process id", "ambiguous-terminal");
    }

    /// <summary>The optional <c>terminal</c> parameter: absent is an answer without a terminal, anything unusable is an error.</summary>
    internal static Answer Read(JsonElement? raw, Func<string, Answer> locate) => raw switch
    {
        null or { ValueKind: JsonValueKind.Null } => new(null),
        { ValueKind: JsonValueKind.String } v => Named(v.GetString()!, locate),
        _ => new(null, "terminal is a pane (%N), a process id or a name", "bad-request"),
    };

    internal static Answer Named(string who, Func<string, Answer> locate) =>
        who.Length is 0 or > MaxChars || who.Any(char.IsControl)
            ? new(null, "terminal is a pane (%N), a process id or a name", "bad-request")
            : locate(who);

    /// <summary>The buttons with every <c>open-terminal:</c> naming the process it goes to, or why one cannot.</summary>
    internal static (IReadOnlyList<PostAction> Actions, Answer? Refused) Settle(IReadOnlyList<PostAction> actions, Func<string, Answer> locate)
    {
        if (!actions.Any(a => a.Effect.StartsWith(Effect, StringComparison.Ordinal))) return (actions, null);
        var settled = new List<PostAction>(actions.Count);
        foreach (var a in actions)
        {
            if (!a.Effect.StartsWith(Effect, StringComparison.Ordinal)) { settled.Add(a); continue; }
            var found = Named(a.Effect[Effect.Length..], locate);
            if (found.Terminal is null) return (actions, found);
            settled.Add(a with { Effect = Effect + found.Terminal.ProcessId });
        }
        return (settled, null);
    }
}
