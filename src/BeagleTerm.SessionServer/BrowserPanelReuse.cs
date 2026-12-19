using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Which browser panel a terminal's open of a web page goes to — decided HERE, once, for every way a
/// terminal opens a page in a panel (<c>beaglectl open --panel</c>, <c>beaglectl browser open</c>, the MCP
/// <c>ui {domain:"browser", cmd:"open"}</c> — all <c>window.call</c> — and <c>$BROWSER</c>, which is
/// <c>process.openUrl</c>). The window only renders the decision: it navigates the panel the decision names
/// when it still has it, and otherwise opens one under that id, beside the terminal that asked.
///
/// <para>
/// <b>The rule.</b> An open is reused by a panel opened earlier for the same SITE (scheme, host and port of
/// the address asked for, before any forward; the loopback names are one host) from the same PROJECT (the
/// project the caller's working directory is in), or — for a terminal in no project — from the same
/// TERMINAL. The panel's id is derived from that key (<see cref="PanelIdFor"/>), so the decision needs no
/// record of what is open and means the same thing after a daemon or window restart: the second open of
/// <c>localhost:8765</c> from an agent in one project navigates the panel the first one made, wherever the
/// user has since put it; the same address from another project's terminal gets its own panel.
/// </para>
///
/// <para>
/// <b>Who is asking is the token's answer.</b> With no proven caller there is no project and no terminal to
/// key on, so nothing is reused and the window places the panel on its active desktop — and the reply says
/// so (<see cref="NoCallerNote"/>), because a page that lands somewhere unexpected otherwise reads as the
/// window's mistake. An explicit <c>reuse: false</c> (<c>open --panel --new</c>) always opens another panel.
/// </para>
/// </summary>
internal static class BrowserPanelReuse
{
    /// <summary>The window.call arg the window navigates or opens under. Never taken from a caller.</summary>
    internal const string PanelIdArg = "reusePanelId";

    /// <summary>The window.call arg naming the terminal the panel goes beside. Never taken from a caller.</summary>
    internal const string BesideArg = "besideProcessId";

    internal const string NoCallerNote =
        "No terminal identity came with this request (no BEAGLE_PROCESS_TOKEN): the panel was opened on the active desktop, and is not reused by a later open.";

    /// <summary>What the window is told: the panel to navigate or open (null = a fresh one), and a note for the reply.</summary>
    internal sealed record Decision(string? PanelId, string? Note);

    /// <summary>
    /// The decision for one open. <paramref name="reuse"/> is the caller's <c>reuse</c> arg: false asks for a
    /// new panel, anything else (true, absent) takes the rule. <paramref name="hostIdentity"/> keeps two hosts'
    /// <c>localhost:8765</c> apart — they are different servers.
    /// </summary>
    internal static Decision Decide(string? url, string? callerProcessId, string? projectKey, bool? reuse, string hostIdentity)
    {
        if (string.IsNullOrEmpty(callerProcessId)) return new Decision(null, NoCallerNote);
        if (reuse == false) return new Decision(null, null);
        var site = SiteOf(url);
        if (site is null) return new Decision(null, null);
        var scope = string.IsNullOrEmpty(projectKey) ? "terminal:" + callerProcessId : "project:" + projectKey;
        return new Decision(PanelIdFor(hostIdentity, scope, site), null);
    }

    /// <summary><c>scheme://host:port</c> of an absolute http(s) address, loopback names folded; null otherwise.</summary>
    internal static string? SiteOf(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            return null;
        var host = u.IsLoopback || u.Host.Equals("0.0.0.0", StringComparison.Ordinal) ? "localhost" : u.IdnHost.ToLowerInvariant();
        return $"{u.Scheme}://{host}:{u.Port}";
    }

    /// <summary>A panel id (a desktop process id) for a reuse key: stable, and not reversible to the project or path.</summary>
    internal static string PanelIdFor(string hostIdentity, string scope, string site)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(hostIdentity + "\n" + scope + "\n" + site));
        return "browser-r" + Convert.ToHexString(hash, 0, 10).ToLowerInvariant();
    }

    /// <summary>This daemon's host, as far as keeping two hosts' panels apart needs: machine, user and instance.</summary>
    internal static string HostIdentity() =>
        $"{Environment.MachineName}\n{Environment.UserName}\n{Environment.GetEnvironmentVariable("BEAGLETERM_INSTANCE") ?? "default"}";

    /// <summary>
    /// A browser <c>open</c>'s args with the decision written in: whatever the caller put under the decision's
    /// own keys is dropped first, so a caller can neither pick the panel nor the place.
    /// </summary>
    internal static JsonElement Apply(JsonElement? args, Decision decision, string? callerProcessId)
    {
        var obj = args is { ValueKind: JsonValueKind.Object } a ? JsonNode.Parse(a.GetRawText())!.AsObject() : new JsonObject();
        obj.Remove(PanelIdArg);
        obj.Remove(BesideArg);
        if (decision.PanelId is { } id) obj[PanelIdArg] = id;
        if (!string.IsNullOrEmpty(callerProcessId)) obj[BesideArg] = callerProcessId;
        return JsonSerializer.SerializeToElement(obj);
    }

    /// <summary>The window's answer with the decision's note added to its <c>notes</c>, or unchanged when there is none.</summary>
    internal static JsonElement? WithNote(JsonElement? result, Decision decision)
    {
        if (decision.Note is null || result is not { ValueKind: JsonValueKind.Object } r) return result;
        var obj = JsonNode.Parse(r.GetRawText())!.AsObject();
        var notes = obj["notes"] as JsonArray ?? new JsonArray();
        if (!notes.Any(n => n?.GetValueKind() == JsonValueKind.String && n.GetValue<string>() == decision.Note))
            notes.Add(decision.Note);
        obj["notes"] = notes;
        return JsonSerializer.SerializeToElement(obj);
    }
}
