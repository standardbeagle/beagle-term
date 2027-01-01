using System.Text.Json;
using BeagleTerm.SessionServer.Settings;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.CommandPolicy;

/// <summary>
/// Command approval on this host (docs/features/command-approval.md):
/// <list type="bullet">
/// <item><c>commandPolicy.judge {command}</c> → <c>{verdict, message?}</c>: what <c>bctl</c> answers Claude with. An <c>/acp</c> chat has a
/// permission level of its own, which is what the user chose there, so its agent always gets <c>off</c>.</item>
/// <item><c>commandPolicy.get</c> → <c>{on, own, builtIn, problem}</c>.</item>
/// <item><c>commandPolicy.set {on?, own?}</c> → the same. The window on the user's computer alone: an agent must not widen what it may do, and a
/// phone doesn't.</item>
/// </list>
/// </summary>
internal sealed class CommandPolicyRpcHandler : RpcHandlerBase
{
    internal const string JudgeMethod = "commandPolicy.judge";
    internal const string GetMethod = "commandPolicy.get";
    internal const string SetMethod = "commandPolicy.set";

    private readonly SettingsFile<CommandPolicySettings> _settings;

    public CommandPolicyRpcHandler(SettingsFile<CommandPolicySettings> settings)
    {
        _settings = settings;
        // Literal names, beside the consts: bctl's capability test reads the daemon's source for them.
        Register("commandPolicy.judge", RpcWork.Plumbing, HandleJudgeAsync);
        Register("commandPolicy.get", RpcWork.Plumbing, (client, request, ct) => client.ReplyAsync(request, Wire(), ct));
        Register("commandPolicy.set", RpcWork.Plumbing, HandleSetAsync);
    }

    private object Wire()
    {
        var now = _settings.Now;
        return new
        {
            on = now.On,
            own = now.Own.Select(o => o.Line),
            builtIn = CommandBlocklist.BuiltIn.Select(b => new { what = b.What, advice = b.Advice }),
            problem = _settings.Problem,
        };
    }

    private Task HandleJudgeAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.GetStringParam("command") is not { } command) return RefuseAsync(client, request, "command is the command line", "bad-request", ct);
        var judged = AgentChatCallers.IsLive(CallerIdentity.Of(client, request).ProcessId) ? new CommandJudgement("off") : _settings.Now.Judge(command);
        return client.ReplyAsync(request, new { verdict = judged.Verdict, message = judged.Message }, ct);
    }

    private async Task HandleSetAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!client.TryDeclareWindow(request) || !client.IsLocalWindow)
        {
            await RefuseAsync(client, request, "Only a BeagleTerm window changes command approval", "not-window", ct);
            return;
        }
        var on = request.GetParam("on") is { ValueKind: not JsonValueKind.Null } given ? given : (JsonElement?)null;
        var own = request.GetParam("own") is { ValueKind: not JsonValueKind.Null } list ? list : (JsonElement?)null;
        if (on is { ValueKind: not (JsonValueKind.True or JsonValueKind.False) }
            || own is { } entries && (entries.ValueKind != JsonValueKind.Array || entries.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String)))
        {
            await RefuseAsync(client, request, "on is true or false, own a list of entries", "bad-request", ct);
            return;
        }
        var wanted = _settings.Now;
        if (on is { } sw) wanted = wanted with { On = sw.GetBoolean() };
        try
        {
            if (own is { } lines)
                wanted = wanted with { Own = [.. lines.EnumerateArray().Select(e => e.GetString()!).Where(l => !string.IsNullOrWhiteSpace(l)).Select(OwnBlock.Parse)] };
            if (wanted.Own.Count > CommandPolicySettings.MaxOwn) throw new FormatException($"at most {CommandPolicySettings.MaxOwn} entries can be made");
        }
        catch (FormatException ex)
        {
            // The words of OwnBlock.Parse, written for the user.
            await RefuseAsync(client, request, $"Not saved: {ex.Message}", "bad-request", ct);
            return;
        }
        // Both in one write: an entry is never missing while the switch is on already.
        var problem = _settings.Write(wanted, (CommandPolicySettings.ApproveName, [wanted.On ? "on" : "off"]), (CommandPolicySettings.BlockName, [.. wanted.Own.Select(o => o.Line)]));
        if (problem is null) await client.ReplyAsync(request, Wire(), ct);
        // Why the settings file does not count, in words made for the user (SettingsFile.Problem).
        else await RefuseAsync(client, request, problem, "failed", ct);
    }

    private static Task RefuseAsync(ServerClient client, JsonRpcRequest request, string message, string reason, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason }, ct);
}
