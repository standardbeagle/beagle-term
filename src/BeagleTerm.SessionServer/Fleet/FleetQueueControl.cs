using System.Text.Json;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>One run tman changed (<c>tman start-now</c> / <c>tman prio</c> <c>--json</c>: <c>{"changed":[…]}</c>).</summary>
internal sealed record FleetQueueChange(string Id, string? Name, string? Queue, int? Priority, long? StartNowAt, string Machine);

/// <summary>
/// The queue controls of tman 0.24 — start a waiting run now, change a run's or a project's place in line — as the
/// daemon performs them (FleetRpcHandler.QueueControl). The rules live here, once, for the window, bctl and MCP alike:
/// who may do what (<see cref="Refusal"/>), the exact tman and fleet-run command lines, and how their answers are read.
/// Nothing here starts a run past the machine's limits: <c>tman start-now</c> checks the room the machine really has
/// (memory in use, what admitted work may still add, a margin) and its pressure guard, and says so in <c>waitingOn</c>.
/// </summary>
internal static class FleetQueueControl
{
    internal const int MinPriority = -9;
    internal const int MaxPriority = 9;
    internal const int MaxReasonChars = 200;

    /// <summary>What a start-now says to tman (and its measured.jsonl) when its asker gave no reason.</summary>
    internal static string DefaultReason(bool byWindow) =>
        byWindow ? "started now from BeagleTerm by the user" : "started now from BeagleTerm by its agent";

    /// <summary>
    /// Why the asker may not do this, or null when it may.
    /// <list type="bullet">
    /// <item>The user's window may do anything; on a run that is not its own (or a whole project) it must say
    /// <c>force: "user"</c> — the panel asked first — exactly as a cancel.</item>
    /// <item>An agent may start, raise or lower its OWN run (the terminal that started it, or its agent session).</item>
    /// <item>An agent may lower (priority ≤ 0) a whole project's queue — yielding is the "scale back" the state review asks
    /// for, and takes nothing from anyone — but never raise one, and never touch another agent's run.</item>
    /// </list>
    /// </summary>
    internal static string? Refusal(bool byWindow, bool force, bool mine, bool project, int? priority)
    {
        if (byWindow) return mine && !project || force ? null : "force-required";
        if (project) return priority is <= 0 ? null : "not-yours";
        return mine ? null : "not-yours";
    }

    internal static bool ValidPriority(int n) => n is >= MinPriority and <= MaxPriority;

    /// <summary>A reason tman can be given on every shell (TmanExec's quoting rules), bounded; null when it cannot.</summary>
    internal static string? CleanReason(string? reason, bool byWindow)
    {
        var r = string.IsNullOrWhiteSpace(reason) ? DefaultReason(byWindow) : reason.Trim();
        if (r.Length > MaxReasonChars) r = r[..MaxReasonChars];
        return TmanExec.IsPlainWord(r) || TmanExec.IsQuotableText(r) ? r : null;
    }

    internal static IReadOnlyList<string> StartNowArgs(string id, string reason) => ["start-now", id, "--reason", reason, "--json"];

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

    private static string Num(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string? Str(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
