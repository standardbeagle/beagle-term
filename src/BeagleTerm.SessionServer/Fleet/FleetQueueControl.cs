using System.Text.Json;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>One run tman changed (<c>tman start-now</c> / <c>tman prio</c> <c>--json</c>: <c>{"changed":[…]}</c>).</summary>
internal sealed record FleetQueueChange(string Id, string? Name, string? Queue, int? Priority, long? StartNowAt, string Machine);

/// <summary>A project's priority as the hub keeps it for its future runs, and each of its waiting runs' (null: not reported).</summary>
internal sealed record ProjectPriorities(int Project, IReadOnlyList<int?> Waiting);

/// <summary>
/// The queue controls of tman 0.24 — start a waiting run now, change a run's or a project's place in line — as the
/// daemon performs them (FleetRpcHandler.QueueControl). The rules live here, once, for the window, bctl and MCP alike:
/// who may do what (<see cref="Refusal"/>, <see cref="ProjectRefusal"/>), the exact tman and fleet-run command lines, and how their answers are read.
/// Nothing here starts a run past the machine's limits: <c>tman start-now</c> checks the room the machine really has
/// (memory in use, what admitted work may still add, a margin) and its pressure guard, and says so in <c>waitingOn</c>.
/// </summary>
internal static class FleetQueueControl
{
    internal const int MinPriority = -9;
    internal const int MaxPriority = 9;
    internal const int MaxReasonChars = 200;

    /// <summary>What a start-now says to tman (and its measured.jsonl) when the user gave no reason.</summary>
    internal const string DefaultReason = "started now from BeagleTerm by the user";

    /// <summary>
    /// Why the asker may not do this, or null when it may.
    /// <list type="bullet">
    /// <item>The user's window may do anything; on a run that is not its own it must say <c>force: "user"</c> — the panel
    /// asked first — exactly as a cancel.</item>
    /// <item>An agent may only lower the priority of its OWN run (the terminal that started it, or its agent session), never
    /// another agent's (<see cref="PrioRefusal"/>). It starts none past the line (<see cref="StartRefusal"/>).</item>
    /// </list>
    /// A whole project is <see cref="ProjectRefusal"/>.
    /// </summary>
    internal static string? Refusal(bool byWindow, bool force, bool mine) =>
        byWindow ? mine || force ? null : "force-required"
        : mine ? null : "not-yours";

    /// <summary>
    /// Why the asker may not start a waiting run now, or null when it may. Only the user may: a start-now passes the whole line,
    /// more than any priority does, and an agent sees its own run waiting and not whose place it takes.
    /// </summary>
    internal static string? StartRefusal(bool byWindow, bool force, bool mine) =>
        Refusal(byWindow, force, mine) ?? (byWindow ? null : "start-is-the-users");

    /// <summary>
    /// Why the asker may not give one run this priority, or null when it may. Raising is the user's: an agent sees its own run
    /// waiting and not whose place it takes. It may set its own run to at most what it has <paramref name="now"/>; null, what
    /// it has could not be read, is a refusal, as for a project.
    /// </summary>
    internal static string? PrioRefusal(bool byWindow, bool force, bool mine, int priority, int? now) =>
        Refusal(byWindow, force, mine) is { } refusal ? refusal
        : byWindow ? null
        : now is not { } has ? "priority-unknown"
        : priority <= has ? null : "not-lower";

    /// <summary>
    /// Why the asker may not give a whole project this priority, or null when it may. The window may, with
    /// <c>force: "user"</c>. An agent may only lower its OWN project — yielding is the "scale back" the state review asks for:
    /// <list type="bullet">
    /// <item><paramref name="own"/>: the daemon proved the caller belongs to it (never the request's word);</item>
    /// <item><paramref name="now"/>: what the project and each of its waiting runs have now. The new value may be above none of
    /// them: "0 or less" is not lower for a project the user set to -5. Null, or any run's priority unknown, is a refusal:
    /// a raise is never risked on a guess.</item>
    /// </list>
    /// </summary>
    internal static string? ProjectRefusal(bool byWindow, bool force, bool own, int priority, ProjectPriorities? now)
    {
        if (byWindow) return force ? null : "force-required";
        if (!own) return "not-your-project";
        if (now is null || now.Waiting.Any(p => p is null)) return "priority-unknown";
        return priority <= now.Project && now.Waiting.All(p => priority <= p) ? null : "not-lower";
    }

    /// <summary>
    /// <c>sh -s</c> on the hub: fleet-run's project priorities (<c>&lt;repo&gt; &lt;n&gt;</c> a line; no file yet means none is
    /// set), between two marks, so a read that failed or was cut off is never taken for "nothing set".
    /// </summary>
    internal const string PrioritiesScript = """
        f=${FLEET_RUN_PRIORITIES:-$HOME/.config/fleet-run/priorities}
        echo priorities-begin
        if [ -e "$f" ]; then cat "$f" || exit 1; echo; fi
        echo priorities-end
        """;

    /// <summary>The project's priority in <see cref="PrioritiesScript"/>'s answer, read as fleet-run reads it (its last valid
    /// line; none is 0); null when the answer is not whole.</summary>
    internal static int? ProjectPriorityIn(string? output, string repo)
    {
        if (output is null) return null;
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var begin = Array.IndexOf(lines, "priorities-begin"); // a login shell may print before it
        if (begin < 0 || lines[^1] != "priorities-end") return null;
        var found = 0;
        foreach (var line in lines[(begin + 1)..^1])
        {
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length >= 2 && f[0] == repo && int.TryParse(f[1], System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out var n) && ValidPriority(n)) found = n;
        }
        return found;
    }

    internal static bool ValidPriority(int n) => n is >= MinPriority and <= MaxPriority;

    /// <summary>A reason tman can be given on every shell (TmanExec's quoting rules), bounded; null when it cannot.</summary>
    internal static string? CleanReason(string? reason)
    {
        var r = string.IsNullOrWhiteSpace(reason) ? DefaultReason : reason.Trim();
        if (r.Length > MaxReasonChars) r = r[..MaxReasonChars];
        return TmanExec.IsPlainWord(r) || TmanExec.IsQuotableText(r) ? r : null;
    }

    internal static IReadOnlyList<string> StartNowArgs(string id, string reason) => ["start-now", id, "--reason", reason, "--json"];

    /// <summary><see cref="StartNowArgs(string, string)"/> for a request that carries the window's grant: tman reads it from stdin.</summary>
    internal static IReadOnlyList<string> GrantedStartNowArgs(string id, string reason) => [.. StartNowArgs(id, reason), "--grant", "-"];

    /// <summary>Longer than any grant a window signs; tman's own bound.</summary>
    internal const int MaxGrantChars = 2048;

    /// <summary>Whether <paramref name="grant"/> has a grant's form: two base64url parts and a dot. Only tman can say whether it proves anything.</summary>
    internal static bool ValidGrant(string? grant) => grant is { Length: > 2 and <= MaxGrantChars } && grant.Count(c => c == '.') == 1
        && grant.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static IReadOnlyList<string> PrioArgs(string id, int priority) => ["prio", id, Num(priority), "--json"];

    /// <summary>Every waiting run of the project on one machine (tman's <c>--label repo=</c>).</summary>
    internal static IReadOnlyList<string> ProjectPrioArgs(string repo, int priority) => ["prio", "--label", "repo=" + repo, Num(priority), "--json"];

    /// <summary>The project's runs from now on too (fleet-run stamps <c>prio=n</c> on them), on the hub that runs fleet-run.</summary>
    internal static IReadOnlyList<string> FleetRunProjectPrioArgs(string repo, int priority) => ["prio", "--project", repo, Num(priority), "--json"];

    /// <summary>Whether a project name may be sent as a label value: a plain word, as tman's labels are.</summary>
    internal static bool ValidRepo(string? repo) => repo is { Length: > 0 and <= 128 } && TmanExec.IsPlainWord(repo) && !repo.Contains('=');

    /// <summary>tman's answer to start-now / prio: <c>exit 3</c> is "no waiting run matched", anything else but 0 a failure.</summary>
    internal static string? FailureOf(TmanResult result, bool viaSsh)
    {
        var verdict = result.Verdict(viaSsh);
        if (verdict != "ok") return verdict;
        return result.ExitCode switch
        {
            0 => null,
            TmanExec.KillNotLive => "not-found",
            TmanExec.StartNowRefused => "would-delay",
            _ => "failed",
        };
    }

    /// <summary>The runs a <c>--json</c> answer names as changed; an older or unexpected answer reads as none.</summary>
    internal static List<FleetQueueChange> ParseChanged(string stdout, string machine)
    {
        var list = new List<FleetQueueChange>();
        if (string.IsNullOrWhiteSpace(stdout)) return list;
        // The answer is one JSON object; tolerate a log line before it.
        var start = stdout.IndexOf('{');
        if (start < 0) return list;
        try
        {
            using var doc = JsonDocument.Parse(stdout[start..], new JsonDocumentOptions { MaxDepth = 16 });
            if (!doc.RootElement.TryGetProperty("changed", out var changed) || changed.ValueKind != JsonValueKind.Array) return list;
            foreach (var c in changed.EnumerateArray())
            {
                if (list.Count >= 256) break;
                if (c.ValueKind != JsonValueKind.Object || Str(c, "id") is not { Length: > 0 and <= 128 } id) continue;
                int? prio = c.TryGetProperty("priority", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pv) ? pv : null;
                long? at = c.TryGetProperty("startNowAt", out var s) && s.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(s.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t.ToUnixTimeMilliseconds() : null;
                list.Add(new FleetQueueChange(id, TmanJson.Bound(Str(c, "name"), 128), TmanJson.Bound(Str(c, "queue"), 64), prio, at,
                    TmanJson.Bound(Str(c, "host"), 128) ?? machine));
            }
        }
        catch (JsonException) { }
        return list;
    }

    /// <summary>
    /// Whether tman's answer says it took the request without the window's proof (<c>startNowGranted: false</c>): the queue may
    /// still hold the run back later. An answer that does not say is not read as a rejection.
    /// </summary>
    internal static bool GrantRejected(string stdout, string id)
    {
        var start = stdout.IndexOf('{');
        if (start < 0) return false;
        try
        {
            using var doc = JsonDocument.Parse(stdout[start..], new JsonDocumentOptions { MaxDepth = 16 });
            return doc.RootElement.TryGetProperty("changed", out var changed) && changed.ValueKind == JsonValueKind.Array
                && changed.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.Object && Str(c, "id") == id
                    && c.TryGetProperty("startNowGranted", out var g) && g.ValueKind == JsonValueKind.False);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// Why tman refused a start-now, from its <c>refused</c> list: the run it would delay, how long that has waited, and when each is
    /// expected to start, all as durations (no clock of another machine or time zone). Null when the answer does not say.
    /// </summary>
    internal static string? DelayText(string stdout)
    {
        var start = stdout.IndexOf('{');
        if (start < 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(stdout[start..], new JsonDocumentOptions { MaxDepth = 16 });
            if (!doc.RootElement.TryGetProperty("refused", out var refused) || refused.ValueKind != JsonValueKind.Array || refused.GetArrayLength() == 0
                || refused[0] is not { ValueKind: JsonValueKind.Object } first
                || !first.TryGetProperty("delays", out var delays) || delays.ValueKind != JsonValueKind.Object
                || TmanJson.Bound(Str(delays, "name") ?? Str(delays, "id"), 128) is not { Length: > 0 } name) return null;
            var text = $"Not started now: it would delay {name}";
            if (Seconds(delays, "waitedSeconds") is { } waited) text += $", which has waited {About(waited)}";
            if (Seconds(delays, "startsInSeconds") is { } starts) text += $" and is expected to start in {About(starts)}";
            text += ". This run keeps its place in line";
            return Seconds(first, "fitsInSeconds") is { } fits ? $"{text} and should have room in {About(fits)}." : text + ".";
        }
        catch (JsonException) { return null; }
    }

    private static double? Seconds(JsonElement o, string n) =>
        o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) && Math.Abs(d) < 1e8 ? d : null;

    private static string About(double seconds)
    {
        var minutes = (int)Math.Round(seconds / 60);
        return minutes < 1 ? "less than a minute" : minutes < 90 ? $"about {Num(minutes)} min" : $"about {Num((int)Math.Round(minutes / 60.0))} h";
    }

    private static string Num(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string? Str(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
