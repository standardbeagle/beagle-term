using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Acp;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The permission level a <c>window.call chat open</c> may carry (<c>beaglectl chat open --permission</c>, the MCP
/// <c>ui</c> tool's <c>chat.open</c>). This daemon is the caller's host and has proved who the caller is, so it decides
/// here, before the window is asked; the window only opens the chat at the level it is handed.
///
/// <para>
/// Ask and Accept edits pass through. <b>Allow all from anyone but a window is put to the user</b>: a question on the
/// calling terminal, in the window that holds it (<see cref="UserConsent.AskOnceAsync"/>), naming the terminal and the
/// agent. Only Allow stamps the call with <see cref="ConsentField"/>, which the window requires before it opens a
/// chat at Allow all; a caller can never supply the stamp itself (it is removed from every call first). A caller with
/// no terminal identity, or whose terminal no window holds, has nowhere to be asked and is refused.
/// </para>
/// </summary>
internal static class ChatOpenPermission
{
    /// <summary>The field the window reads as "the user allowed this level"; set only here.</summary>
    public const string ConsentField = "permissionConsent";

    internal sealed record Refusal(string Reason, string Detail);

    /// <summary>
    /// <paramref name="args"/> as the window may receive them, or why the call is refused. <paramref name="ask"/> puts
    /// the question to the user and is called only for a non-window caller asking for Allow all.
    /// </summary>
    public static async Task<(JsonElement? Args, Refusal? Refused)> PrepareAsync(
        JsonElement? args, bool callerIsWindow, string? callerProcessId,
        Func<string, string, Task<UserConsent.Outcome>>? ask)
    {
        if (args is not { ValueKind: JsonValueKind.Object } a) return (args, null);
        var node = JsonNode.Parse(a.GetRawText())!.AsObject();
        node.Remove(ConsentField);

        var text = node["permission"] is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;
        if (node.ContainsKey("permission") && AcpPermissionPolicy.Parse(text) is null)
            return (null, new Refusal("invalid", "permission must be ask, accept-edits, review or allow-all"));
        // Reviews run commands with nobody looking, so they are the user's to turn on — and a caller gains nothing by
        // asking: its chat starts at Ask and the user chooses in the chat's header.
        if (AcpPermissionPolicy.Parse(text) == AcpPermissionLevel.Review && !callerIsWindow)
            return (null, new Refusal("refused", "BeagleTerm reviews is turned on by the user, in the chat itself"));
        var isAcp = node["kind"] is JsonValue kv && kv.TryGetValue<string>(out var kind) && kind == "acp";
        // An allow-all flag in the agent's command line asks for Allow all just as the field does; the field, when given, wins.
        if (AcpPermissionPolicy.Parse(text) == AcpPermissionLevel.AllowAll || (text is null && isAcp && NamesAllowAll(node)))
        {
            if (!isAcp)
                return (null, new Refusal("invalid", "permission applies to an acp chat only"));
            if (!callerIsWindow)
            {
                if (callerProcessId is null || ask is null)
                    return (null, new Refusal("refused",
                        "Allow all needs the user's consent, asked on the terminal that requests it: run this in a BeagleTerm terminal"));
                var outcome = await ask(callerProcessId, AgentOf(node) ?? AcpService.DefaultAgentCommand).ConfigureAwait(false);
                if (outcome != UserConsent.Outcome.Allowed)
                    return (null, new Refusal("refused", outcome == UserConsent.Outcome.Declined
                        ? "The user declined Allow all for this chat"
                        : "The user did not allow Allow all for this chat"));
            }
            node[ConsentField] = "user";
        }
        return (JsonSerializer.SerializeToElement(node), null);
    }

    /// <summary>The agent's command line as the window reads it: <c>agent</c>, else <c>command</c>.</summary>
    private static string? AgentOf(JsonObject node) => Text(node["agent"]) ?? Text(node["command"]);

    private static string? Text(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static bool NamesAllowAll(JsonObject node)
    {
        try { return AcpService.ResolveAgent(AgentOf(node)).AllowAll; }
        catch (AcpUserFacingException) { return false; } // a bad command line is the create's error to report
    }

    /// <summary>The question's words: who asks, for which agent, and what Allow all means.</summary>
    public static (string Title, string Detail) Question(string? terminalName, string agent) => (
        "Open an agent chat that approves everything?",
        $"**{(terminalName is null ? "This terminal" : $"The terminal \"{UserConsent.Clean(terminalName)}\"")}** wants to open " +
        $"an **{UserConsent.Clean(agent)}** chat at **Allow all**: BeagleTerm would approve every permission the agent " +
        "asks for — edits and commands — without showing it to you. Each approval is still recorded in the chat.");
}
