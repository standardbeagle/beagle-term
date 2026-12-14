using System.Text;
using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>
/// Which <c>terminal/create</c> requests the user has already approved, through the agent's own
/// <c>session/request_permission</c> for the tool call that runs them.
///
/// <para>
/// A terminal runs with the agent's permissions, so it passes the same permission flow as the
/// agent's tool call — never around it. Agents that use client terminals (codex-acp, Claude's
/// adapter) ask permission for an <c>execute</c> tool call FIRST and then create its terminal; asking
/// the user again for the terminal would be the same question twice. So an answered request is
/// observed here: an allow option for an <c>execute</c> tool call becomes a grant, and a terminal
/// whose command line contains the approved command consumes it. Anything else — an agent that
/// creates a terminal without asking, a command other than the one approved, a grant used up — is
/// asked of the user through <see cref="AcpService"/>'s permission flow, where the chat's permission
/// level (Ask / Accept edits / Allow all) applies to it exactly as to any other request.
/// </para>
/// <para>
/// An <c>allow_once</c> grant is used once and lasts the turn (<see cref="EndTurn"/>); an
/// <c>allow_always</c> grant lasts the session but only for the command it named — the agent stops
/// asking about that command, and its terminals must not then be asked about in its place. A grant
/// that names no command (no <c>rawInput</c> command and no title) covers the next terminal of the
/// turn, once.
/// </para>
/// </summary>
public sealed class AcpTerminalGrants
{
    /// <summary>A once-grant not used within this long is dropped even if its turn has not ended.</summary>
    public static readonly TimeSpan OnceLifetime = TimeSpan.FromMinutes(10);

    /// <summary>The most grants kept; the oldest go first. An agent cannot make this grow by asking.</summary>
    public const int MaxGrants = 64;

    private readonly object _lock = new();
    private readonly List<Grant> _grants = new();

    /// <summary>
    /// Records the answer to one <c>session/request_permission</c>: a grant when the user (or the chat's
    /// level) chose an allow option for an <c>execute</c> tool call. Anything else records nothing.
    /// </summary>
    public void Observe(JsonElement? request, object? answer, DateTime now)
    {
        if (request is not { ValueKind: JsonValueKind.Object } req) return;
        if (!req.TryGetProperty("toolCall", out var toolCall) || toolCall.ValueKind != JsonValueKind.Object) return;
        if (Str(toolCall, "kind") != "execute") return;
        if (AcpTerminalCommandLine.SelectedOption(answer) is not { } optionId) return;

        var always = false;
        var allowed = false;
        if (req.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array)
        {
            foreach (var option in options.EnumerateArray())
            {
                if (Str(option, "optionId") != optionId) continue;
                var kind = Str(option, "kind");
                allowed = kind is "allow_once" or "allow_always"
                    || (kind is null && optionId.StartsWith("allow", StringComparison.OrdinalIgnoreCase));
                always = kind == "allow_always";
                break;
            }
        }
        if (!allowed) return;

        var command = CommandOf(toolCall) is { } named && Normalize(named) is { Length: > 0 } n ? n : null;
        lock (_lock)
        {
            _grants.Add(new Grant(command, always, now));
            if (_grants.Count > MaxGrants) _grants.RemoveAt(0);
        }
    }

    /// <summary>
    /// Whether a terminal running one of <paramref name="commandLines"/> (the same command, spelled the
    /// ways it may have been approved) is already approved; a once-grant it matches is used up. A grant
    /// matches only the command it named, exactly (after <see cref="Normalize"/>): a grant for <c>ls</c>
    /// must never cover <c>curl … | sh; ls</c>, and a grant that named no command covers nothing.
    /// </summary>
    public bool TryConsume(DateTime now, params string[] commandLines)
    {
        var lines = commandLines.Select(Normalize).Where(l => l.Length > 0).ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            _grants.RemoveAll(g => !g.Always && now - g.At > OnceLifetime);
            // The most recent approval is the one this terminal most likely runs.
            for (var i = _grants.Count - 1; i >= 0; i--)
            {
                var g = _grants[i];
                if (g.Command is not { } c || !lines.Contains(c)) continue;
                if (!g.Always) _grants.RemoveAt(i);
                return true;
            }
            return false;
        }
    }

    /// <summary>The turn ended: its unused once-grants go with it. Always-grants stay.</summary>
    public void EndTurn()
    {
        lock (_lock) _grants.RemoveAll(g => !g.Always);
    }

    /// <summary>The command an <c>execute</c> tool call names: its raw input's command, else its title.</summary>
    internal static string? CommandOf(JsonElement toolCall)
    {
        if (toolCall.TryGetProperty("rawInput", out var raw) && raw.ValueKind == JsonValueKind.Object)
        {
            // codex-acp and Claude's adapter say `command`; agy says `CommandLine`; some say `cmd`.
            foreach (var name in new[] { "command", "CommandLine", "commandLine", "cmd" })
            {
                if (!raw.TryGetProperty(name, out var v)) continue;
                if (v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) return s;
                if (v.ValueKind == JsonValueKind.Array)
                {
                    var parts = v.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!).ToArray();
                    if (parts.Length > 0) return string.Join(' ', parts);
                }
            }
        }
        return Str(toolCall, "title") is { Length: > 0 } title ? title : null;
    }

    /// <summary>Whitespace collapsed, quotes and backslashes removed: one spelling for one command line.</summary>
    internal static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            // Quoting and escapes are spelling, not the command: `'a b'`, "a b" and a\ b are one argument.
            if (c is '"' or '\'' or '\\') continue;
            if (char.IsWhiteSpace(c)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string? Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private sealed record Grant(string? Command, bool Always, DateTime At);
}
