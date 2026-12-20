using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The why-line (<see cref="ActivityWhy"/>): what each terminal waits on (<see cref="ProcessWaits"/>, reported by a
/// window as <c>process.reportWaits</c>) joined with what this daemon knows of its activity. One place builds the
/// facts, so <c>process.activity</c>, <c>process.listActivity</c> and <c>msg.directory</c> say the same thing.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>What each terminal waits on, as windows report it.</summary>
    internal ProcessWaits Waits { get; } = new();

    private void RegisterWhyMethods()
    {
        Register("process.reportWaits", RpcWork.Plumbing, HandleReportWaits);
        Feature("process.reportWaits");
    }

    /// <summary>The why-line for a terminal now, from its verdict and quiet (already read by the caller).</summary>
    internal ActivityWhy.Why? WhyOf(ManagedProcess process, ActivityClassifier.Verdict? verdict, ActivityQuiet.Quiet? quiet, DateTime now)
    {
        var facts = process.WhyFacts(verdict, now);
        // A terminal the user ignores is not in the Needs you list either.
        var asks = !process.IsService && process.CurrentSurface().Inferred is { State: StateSummary.InferredStatus.NeedsInput } guess
            && AttentionOf?.Invoke(process.Model.Id) is not { Ignored: true } ? guess.Title : null;
        return ActivityWhy.Decide(new ActivityWhy.Facts(verdict, quiet, facts.LastActivityAt, facts.RunningTool,
            facts.Tools, facts.Subagents, process.IsSuspended, facts.ChildBusy, Waits.Of(process.Model.Id, now), now, facts.Steps,
            process.DetectedAgent is not null, asks));
    }

    /// <summary>One live terminal as <c>project.summary</c> reads it: its state and its why-line from one verdict.</summary>
    internal Capabilities.ProjectView.LiveTerminal ProjectTerminalOf(ManagedProcess process)
    {
        var m = process.Model;
        var now = ActivityClock.GetUtcNow().UtcDateTime;
        var verdict = process.CurrentActivity(now);
        var (state, why) = Shown(m.Id, verdict?.State, WhyOf(process, verdict, process.QuietOf(verdict, now), now));
        return new Capabilities.ProjectView.LiveTerminal(m.Id, NameOf(m.Id) ?? m.Name, process.DetectedAgent,
            state ?? ActivityClassifier.Unknown, m.StartedAt, m.Pid, CurrentCwdOf(process) ?? process.LaunchCwd, why, PromptOf(process, verdict));
    }

    /// <summary>
    /// <c>process.reportWaits {source, ttlMs?, terminals: [{processId, waits: [{noun, state, where?, position?, reason?,
    /// flag?}]}]}</c> → <c>{accepted}</c>. A window's facts about what this daemon's terminals wait on — a run another
    /// daemon watches, joined to the terminal that started it. Only the user's window may say it (it is the one that
    /// reaches both sides); every field is display text, bounded here. Each terminal's list replaces what the same
    /// source said of it before; an empty list takes it back; a terminal this daemon does not run is skipped.
    /// </summary>
    private async Task HandleReportWaits(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (!client.IsWindow)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only the window reports what terminals wait on",
                new { reason = "not-window" }, ct);
            return;
        }
        var source = ActivityWhy.Bound(request.GetStringParam("source"), ProcessWaits.MaxSourceChars);
        if (source is null || request.GetParam("terminals") is not { ValueKind: JsonValueKind.Array } terminals)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing 'source' or 'terminals'",
                new { reason = "bad-request" }, ct);
            return;
        }
        var ttl = request.GetParam("ttlMs") is { ValueKind: JsonValueKind.Number } t && t.TryGetInt64(out var ms) && ms > 0
            ? TimeSpan.FromMilliseconds(Math.Min(ms, (long)ProcessWaits.MaxTtl.TotalMilliseconds)) : ProcessWaits.DefaultTtl;
        var now = ActivityClock.GetUtcNow().UtcDateTime;
        var accepted = 0;
        foreach (var terminal in terminals.EnumerateArray().Take(ProcessWaits.MaxTerminalsPerReport))
        {
            if (terminal.ValueKind != JsonValueKind.Object
                || !terminal.TryGetProperty("processId", out var pid) || pid.ValueKind != JsonValueKind.String
                || pid.GetString() is not { Length: > 0 and <= 128 } processId
                || !TryGetLiveProcess(processId, out _)) continue;
            var waits = new List<ActivityWhy.Wait>();
            if (terminal.TryGetProperty("waits", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var el in list.EnumerateArray().Take(ProcessWaits.MaxWaitsPerTerminal))
                    if (ProcessWaits.Parse(el) is { } w) waits.Add(w);
            Waits.Report(source, processId, waits, ttl, now);
            accepted++;
        }
        // The tick decides the line and tells every window when it changed.
        ActivityNudge?.Invoke();
        await client.ReplyAsync(request, new { accepted }, ct);
    }
}
