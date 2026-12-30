using System.Text.Json;
using BeagleTerm.Mosh;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.SessionServer.RemoteTerminals;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>process.spawn {remote: {mayCompile}}</c>: a terminal on the other computer of a PowerShell remoting
/// session, or with <c>{mosh}</c> of a Mosh session. Only a caller
/// that says so gets one, and only there: without it such a session refuses a terminal as before, and with it a session of this
/// computer refuses.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>What a start may ask for on this computer only. Refused rather than left out: the program would run without it.</summary>
    private static readonly string[] OnlyHere = ["env", "secrets", "template", "endWithParent", "launch", "rerun", "adoptQueueOf", "threadOf", "threadItem", "cwdOf"];

    /// <summary>Also when it is said wrongly: such a request is refused, and never taken for a start on this computer.</summary>
    internal static bool AsksForRemoteTerminal(JsonRpcRequest request) =>
        request.GetParam("remote") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.False or JsonValueKind.Undefined) };

    private async Task StartRemoteTerminalAsync(ServerClient client, JsonRpcRequest request, string? continueOf, SessionManagerInstance sm,
        TileStarts.Start? start, TileStarts.InlineStart? inline, int cols, int rows, Action<ManagedProcess>? begun, CancellationToken ct)
    {
        Task RefuseAsync(string message, string refusal)
        {
            const string reason = "remote-terminal-refused";
            if (start is not null) start.Refusal = (reason, refusal, message);
            return client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason, refusal }, ct);
        }

        if (request.GetParam("remote") is not { ValueKind: JsonValueKind.Object } how)
        {
            await RefuseAsync("'remote' must be an object", "BadRequest");
            return;
        }
        if (sm.HostLabelElsewhere is not { } hostLabel)
        {
            await RefuseAsync("This session is not connected to another computer", "NotRemote");
            return;
        }
        var here = OnlyHere.FirstOrDefault(name => request.GetParam(name) is { ValueKind: not (JsonValueKind.Null or JsonValueKind.False) })
            ?? (request.GetParam("usePty") is { ValueKind: JsonValueKind.False } ? "usePty" : null);
        if (here is not null)
        {
            await RefuseAsync($"'{here}' can't be used for a terminal on another computer", "OnlyHere");
            return;
        }
        var command = request.GetStringParam("command") is { Length: > 0 } named ? named : null;
        var args = ArgsOf(request);
        var folder = request.GetStringParam("cwd") is { Length: > 0 } asked ? asked : null;
        if (!LaunchLimits.Fits(command ?? "", args) || args?.Prepend(command).Append(folder).Any(a => a?.Contains('\0') == true) == true)
        {
            await RefuseAsync("The command line can't be sent to the other computer", "CommandLine");
            return;
        }
        var (tags, tagsError) = ReadTags(request, "tags", daemonSelf: client.IsDaemonSelf);
        if (tags is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, tagsError!, new { reason = "bad-tags" }, ct);
            return;
        }

        using var mosh = MoshStart.Read(how.TryGetProperty(MoshStart.Param, out var given) ? given : null);
        if (mosh is null && sm.NeedsMoshStart(command))
        {
            // Before the start is noted: nothing has begun, and the same request comes again.
            await client.ReplyErrorAsync(request, JsonRpcProtocol.MoshStartRequired, $"{hostLabel} needs a mosh-server started for this terminal", ct);
            return;
        }

        var processId = SessionManagerInstance.NewProcessId();
        if (start is not null)
        {
            if (ct.IsCancellationRequested) return;
            if (!start.Begin(processId))
            {
                start.Refusal = ("not-saved", null, StartNotSaved);
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, StartNotSaved, new { reason = "not-saved" }, ct);
                return;
            }
        }
        inline?.Begin(processId);

        try
        {
            var mayCompile = how.TryGetProperty("mayCompile", out var yes) && yes.ValueKind == JsonValueKind.True;
            var managed = sm.Mosh is not null
                ? await sm.StartMoshTerminalAsync(command, args, mosh, cols, rows, processId, OnProcessExited, ct)
                    ?? throw new RemoteTerminalRefusedException("Ended", $"The first terminal on {hostLabel} has ended already. Open another.")
                : await sm.StartRemoteTerminalAsync(command, args, folder, cols, rows, mayCompile, processId, OnProcessExited, ct);
            inline?.Keep();

            // Before it can be found: whoever takes it from then on is its owner.
            _processOwners[managed.Id] = client.Id;
            _processIndex.TryAdd(managed.Id, managed);
            if (start is not null) start.StartedAs(managed.Id);
            else TileStarts.Unnamed(SessionManagerRegistry.SessionKeyOf(sm.IndexKey), managed.Id, TileStarts.DigestOf(command, args));
            RecordStarter(managed.Id, CallerIdentity.Of(client, request).ProcessId);
            SetInitialTags(managed, tags);
            WireIndexed(managed);
            // The record of the terminal it takes the place of is used up, as for one of this computer.
            if (continueOf is not null && Ledger?.Peek(continueOf) is not null) _successors.TryAdd(continueOf, managed.Id);
            TakeContinuation(continueOf, autoContinueOff: true, heldBy: managed.Id);
            // No folder: this server would take it for one of this computer. Never an operation that is run again by itself ("launch" is refused).
            _operations?.Begin("process", managed.Id, sm.Id, managed.Model.Command);
            ServerLog.Log($"process.spawn: id={managed.Id} on another computer sm={sm.Id} command={CommandLog.Name(managed.Model.Command, managed.Model.Args)}");

            if (await AnswerStartAsync(client, request, managed, () => new
                {
                    processId = managed.Id,
                    sessionManagerId = sm.Id,
                    command = managed.Model.Command,
                    args = managed.Model.Args,
                    cwd = folder,
                    remote = new { host = hostLabel },
                }, ct))
                managed.TellIfTaken(client);
            else NobodyHeard(client, managed);
            managed.StartReading();
            begun?.Invoke(managed);
            LetGoIfDisconnected(client, managed);
        }
        catch (RemoteTerminalRefusedException ex) { await RefuseAsync(ex.Message, ex.Reason); }
        catch (PsRemoteException ex) { await RefuseAsync(ex.Message, ex.Reason.ToString()); }
        catch (PtyHost.PtyHostSpawnUnsureException unsure)
        {
            RpcErrorScrub.LogFault("process.spawn", unsure);
            start?.Unsure(unsure.Message);
            inline?.Keep();
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, unsure.Message, new { reason = PtyHost.PtyHostSpawnUnsureException.Reason }, ct);
        }
        catch (Exception ex)
        {
            if (request.IsNotification) RpcErrorScrub.LogFault("process.spawn", ex);
            else await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.spawn", ex, ct);
        }
    }
}
