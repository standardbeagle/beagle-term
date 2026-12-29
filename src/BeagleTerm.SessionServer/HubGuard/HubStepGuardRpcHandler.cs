using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.HubGuard;

/// <summary>
/// <c>guard.check {tool, real, bare?, args[], pid, tman?}</c> → <c>{action: "run"|"capped"|"refuse", exec?: [...], message?,
/// exitCode?}</c>: the hub step guard's answer for one step a terminal's shim caught (<see cref="HubStepGuard"/>, which
/// holds the rule). <c>bctl guard run</c> asks it and execs <c>exec</c>, or prints <c>message</c> and exits
/// <c>exitCode</c>. Who started the step is read here, never claimed: the asker's parents from <c>/proc</c> up to this
/// daemon, and the override from the asker's own environment.
/// </summary>
internal sealed class HubStepGuardRpcHandler : RpcHandlerBase
{
    internal const int MaxArgs = 512;
    internal const int MaxArgChars = 8192;

    private readonly Func<int, AgentProcessDetector.ProcInfo?> _lookup;
    private readonly Func<int, IReadOnlyDictionary<string, string>> _environ;
    private readonly Func<HubStepGuard.TmanConfig?> _config;
    private readonly int _daemonPid;

    public HubStepGuardRpcHandler(Func<int, AgentProcessDetector.ProcInfo?>? lookup = null, Func<int, IReadOnlyDictionary<string, string>>? environ = null,
        Func<HubStepGuard.TmanConfig?>? config = null, int? daemonPid = null)
    {
        _lookup = lookup ?? (pid => HubStepGuard.ReadProc(pid));
        _environ = environ ?? (pid => HubStepGuard.ReadEnviron(pid));
        _config = config ?? (() => HubStepGuard.TmanConfig.Read());
        _daemonPid = daemonPid ?? Environment.ProcessId;
        Register(HubStepGuard.Method, RpcWork.Plumbing, HandleAsync);
    }

    private async Task HandleAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var tool = request.GetStringParam("tool");
        var real = request.GetStringParam("real");
        var bare = request.GetStringParam("bare");
        var tman = request.GetStringParam("tman");
        var args = new List<string>();
        var ok = tool is not null && HubStepGuard.Tools.Contains(tool) && real is { Length: > 0 and <= MaxArgChars }
            && bare is null or { Length: > 0 and <= MaxArgChars } && (tman is null || tman.Length <= MaxArgChars);
        if (ok && request.GetParam("args") is { ValueKind: System.Text.Json.JsonValueKind.Array } a)
        {
            foreach (var e in a.EnumerateArray())
            {
                if (e.ValueKind != System.Text.Json.JsonValueKind.String || args.Count >= MaxArgs) { ok = false; break; }
                var s = e.GetString()!;
                if (s.Length > MaxArgChars) { ok = false; break; }
                args.Add(s);
            }
        }
        var pid = request.GetParam("pid") is { ValueKind: System.Text.Json.JsonValueKind.Number } p && p.TryGetInt32(out var n) && n > 1 ? n : 0;
        if (!ok || pid == 0)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "guard.check needs a guarded tool, its real path, its arguments and the asker's pid", new { reason = "bad-request" }, ct);
            return;
        }
        await client.ReplyAsync(request, Answer(tool!, real!, args, pid, tman, bare), ct);
    }

    /// <summary>The reply for one step, as the wire carries it.</summary>
    internal object Answer(string tool, string real, IReadOnlyList<string> args, int pid, string? tman, string? bare = null)
    {
        var config = _config();
        HubStepGuard.Decision d;
        if (!HubStepGuard.Enabled(config, Environment.GetEnvironmentVariable(HubStepGuard.OptOutVar)))
            d = new HubStepGuard.Decision("run", [real, .. args], null);
        else
        {
            config ??= new HubStepGuard.TmanConfig(null, null, false);
            var (agent, inTmanRun) = HubStepGuard.Above(pid, _daemonPid, _lookup);
            var hubOk = agent is not null && HubStepGuard.HubOk(_environ(pid), config.OverrideEnv);
            d = HubStepGuard.Decide(tool, real, args, tman, agent, hubOk, config, bare, inTmanRun);
            if (agent is not null) ServerLog.Log($"hub step guard: {d.Action} {CommandLog.Name(tool, args)} (asked by pid {pid} under {agent}{(hubOk ? ", override" : "")})");
        }
        return new { action = d.Action, exec = d.Exec, message = d.Message, exitCode = d.Exec is null ? HubStepGuard.RefusedExitCode : (int?)null };
    }
}
