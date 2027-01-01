using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer.Enhanced;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The wire of <see cref="EnhancedCommands"/>: the <c>enhance {key, rules}</c> a typed line's exec carries, and the two
/// questions the window asks about the rules. The caller passes the user's stored rules as they are; what they mean is
/// decided here.
/// </summary>
internal sealed partial class SmRpcHandler
{
    /// <summary><c>sm.enhancePreview {sessionId, command, bashMode, cwd?, enhance}</c>: what each key would do with this line, without doing it.</summary>
    internal const string EnhancePreviewMethod = "sm.enhancePreview";

    /// <summary><c>sm.enhanceRules {rules}</c>: the rules in force, and what is wrong with the stored ones.</summary>
    internal const string EnhanceRulesMethod = "sm.enhanceRules";

    private void RegisterEnhanced()
    {
        Register(EnhancePreviewMethod, RpcWork.Plumbing, HandleSmEnhancePreview);
        Register(EnhanceRulesMethod, RpcWork.Plumbing, HandleSmEnhanceRules);
    }

    /// <summary>The rule for the line and key of this exec, or null to run the line as typed.</summary>
    private static async Task<EnhancedMatch?> EnhanceAsync(SessionManagerInstance sm, JsonRpcRequest request, string command,
        bool bashMode, string? cwd, CancellationToken ct)
    {
        if (request.GetParam("enhance") is not { ValueKind: JsonValueKind.Object } enhance) return null;
        var key = StringOf(enhance, "key");
        if (key is not ("enter" or "other" or "enhanced")) return null;
        var match = await MatchAsync(sm, StringOf(enhance, "rules"), command, bashMode, cwd, ct, starts: true);
        // "enhanced" is a run again of a block that ran enhanced, whatever the keys do by now.
        return match is not null && (key == "enhanced" || (key == "enter" ? match.Enter : match.Other) == EnhancedChoice.Enhanced) ? match : null;
    }

    private static async Task<EnhancedMatch?> MatchAsync(SessionManagerInstance sm, string? rules, string command, bool bashMode,
        string? cwd, CancellationToken ct, bool starts = false)
    {
        // A PowerShell remoting session runs its lines on a host this server cannot look at.
        if (sm.ConnectionKind != ConnectionKind.Local) return null;
        // Off the client's read loop: reading the aliases can wait for the session's runspace host.
        var match = await Task.Run(() => EnhancedCommands.Match(command, bashMode, EnhancedRules.Read(rules), () => sm.CommandAliases(ct)), ct);
        // `git checkout topic` may still be running: judged now, the rebase after it would be about the branch before.
        if (starts && match?.View?.Rebase is not null && !sm.ExecQueue.IsIdle) return match with { AskInTurn = true };
        return match?.View is { } view ? Fitted(match, await view.AppliesAsync(string.IsNullOrEmpty(cwd) ? sm.Cwd : cwd, ct)) : match;
    }

    private static EnhancedMatch? Fitted(EnhancedMatch match, ViewFit fit) =>
        fit == ViewFit.No ? null : match with { Unchecked = fit == ViewFit.Unknown };

    private const string NothingRan = "Nothing ran. After the command before it, this line has nothing to preview here. "
        + "Run it again, or use Ctrl+Enter for the standard command.";
    private const string NotCompared = "git took too long to answer, so BeagleTerm did not check that this preview shows what git rebase would do.";

    /// <summary>
    /// The line of one execution: the typed one, or what its rule runs instead with the title the transcript keeps. A
    /// view that cannot open leaves the typed line, with a note that says why.
    /// </summary>
    private static async Task<(string Line, bool Bash, string? Instead, string? Note)> RunInsteadAsync(EnhancedMatch? match, string typed,
        bool bashMode, string cwd, CancellationToken ct)
    {
        if (match is null) return (typed, bashMode, null, null);
        if (match.View?.Unavailable(cwd) is { } reason)
            return (typed, bashMode, null, $"{match.Title} could not open: {reason}. The standard command ran.");
        if (match is { AskInTurn: true, View: { } view })
        {
            // Not git's own rebase: the user was told that a preview opens, and the branch may be another one by now.
            if (Fitted(match, await view.AppliesAsync(cwd, ct)) is not { } fitted)
                return ($"Write-Error {TypedCommandWords.QuotePowerShell(NothingRan)}", false, match.Title, null);
            match = fitted;
        }
        var (line, bash) = match.LineIn(cwd, bashMode);
        return (line, bash, match.Title, match.Unchecked ? NotCompared : null);
    }

    /// <summary>One line of the server's own in the command's block, kept in its transcript like the command's output.</summary>
    private static void ReportOutput(SessionManagerInstance sm, string sessionId, string executionId, SmExecutionRecord record, string text) =>
        record.TryReport((sm, sessionId, executionId, record, output: new OutputBlock { Content = text, Stream = OutputStream.Information }), static s =>
        {
            s.record.FlushHeldLocked();
            s.sm.Console.AppendOutput(s.output, s.executionId);
            _ = s.sm.SendNotificationAsync(JsonRpcProtocol.SerializeNotification("sm.output", new { s.sessionId, s.executionId, s.output }));
        });

    /// <summary>
    /// What the exec's reply says ran instead. <c>unavailable</c> only when it is certain now: behind other commands the
    /// folder may still change, and the command's own turn decides (<see cref="RunInsteadAsync"/>).
    /// </summary>
    private static object? EnhancedReply(SessionManagerInstance sm, EnhancedMatch? match, string? cwd) => match is null ? null : new
    {
        ruleId = match.RuleId,
        title = match.Title,
        view = match.View is not null,
        unavailable = sm.ExecQueue.IsIdle ? match.View?.Unavailable(string.IsNullOrEmpty(cwd) ? sm.Cwd : cwd) : null,
    };

    private async Task HandleSmEnhancePreview(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var id = request.GetStringParam("sessionId") ?? request.GetStringParam("sessionManagerId");
        if (string.IsNullOrEmpty(id) || !_registry.TryGet(id, out var sm))
        {
            await ReplySessionManagerNotFoundAsync(client, request, id ?? "", cancellationToken);
            return;
        }
        var command = request.GetStringParam("command");
        var cwd = request.GetStringParam("cwd");
        var bashMode = request.GetParam("bashMode")?.ValueKind != JsonValueKind.False;
        var rules = request.GetParam("enhance") is { ValueKind: JsonValueKind.Object } enhance ? StringOf(enhance, "rules") : null;
        var match = string.IsNullOrEmpty(command) ? null : await MatchAsync(sm, rules, command, bashMode, cwd, cancellationToken);
        await client.ReplyAsync(request, new
        {
            match = match is null ? null : new
            {
                ruleId = match.RuleId,
                title = match.Title,
                view = match.View is not null,
                enter = Name(match.Enter),
                other = Name(match.Other),
                // Set when the view cannot open here, so the standard command would run whichever key is pressed.
                unavailable = match.View?.Unavailable(string.IsNullOrEmpty(cwd) ? sm.Cwd : cwd),
            },
        }, cancellationToken);
    }

    private static async Task HandleSmEnhanceRules(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var rules = EnhancedRules.Read(request.GetStringParam("rules"));
        await client.ReplyAsync(request, new
        {
            version = EnhancedRules.Version,
            readable = rules.Readable,
            enter = Name(rules.Enter),
            rules = rules.Rules.Select(r => new
            {
                id = r.Id,
                builtIn = r.BuiltIn,
                match = r.Patterns.Select(p => p.Text),
                title = r.Title,
                view = r.View?.Id,
                run = r.Run,
                standard = r.KeepsStandard,
                choice = r.Choice is { } c ? Name(c) : null,
            }),
            problems = rules.Problems.Select(p => new { rule = p.Rule, message = p.Message }),
            views = EnhancedView.All.Select(v => new { id = v.Id, title = v.Title }),
        }, cancellationToken);
    }

    private static string Name(EnhancedChoice choice) => choice.ToString().ToLowerInvariant();

    private static string? StringOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
