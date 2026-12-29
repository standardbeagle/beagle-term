using BeagleTerm.Mosh;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.Mosh;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>sm.connect</c> for a <c>mosh://</c> URI: a session whose terminals this daemon speaks Mosh to. The window signs in to the host
/// over SSH, because only it can ask the user, and hands over what it started there (<see cref="MoshStart"/>).
/// </summary>
internal sealed partial class SmRpcHandler
{
    /// <summary>A new server says something at once; several round trips of a poor network, with losses, fit in this.</summary>
    internal static readonly TimeSpan MoshAnswersWithin = TimeSpan.FromSeconds(10);

    /// <summary>A Mosh session with no terminal yet. Null when the address can't be read; it must never become a session of this computer.</summary>
    private static SessionManagerInstance? MoshSessionOf(string id, string clientId, string? uri, MoshPtyConnection? first = null)
    {
        try
        {
            if (TransportConfig.Parse(uri ?? "") is MoshTransportConfig config) return new SessionManagerInstance(id, clientId, config, first);
        }
        catch (ArgumentException) { }
        ServerLog.Log($"the address of Mosh session {id[..Math.Min(8, id.Length)]} could not be read", "mosh");
        return null;
    }

    private async Task ConnectMoshAsync(ServerClient client, JsonRpcRequest request, string indexKey, string connectionUri, CancellationToken ct)
    {
        MoshTransportConfig? config = null;
        try { config = TransportConfig.Parse(connectionUri) as MoshTransportConfig; }
        catch (ArgumentException) { }
        if (config is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Not a mosh:// address", ct);
            return;
        }

        using var start = MoshStart.Read(request.GetParam(MoshStart.Param));
        if (start is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.MoshStartRequired, $"{config.HostLabel} needs a mosh-server started for this session", ct);
            return;
        }

        var sessionId = Guid.NewGuid().ToString("N");
        var first = await MoshPtyConnection.OpenAsync(config.HostLabel, start, 80, 24, MoshAnswersWithin, ct);
        if (first is null)
        {
            var blocked = MoshServerLaunch.UdpBlocked(start.Hosts[0].Port, config.SshUri);
            ServerLog.Log($"{config.ConnectionKey}: no answer from {start.Hosts.Count} address(es), UDP port {start.Hosts[0].Port}", "mosh");
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, blocked.Sentence(config.HostLabel), new { setup = blocked.ForClient() }, ct);
            return;
        }

        SessionManagerInstance sm;
        try { sm = new SessionManagerInstance(sessionId, client.Id, config, first); }
        catch (Exception ex)
        {
            first.Dispose();
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "sm.connect", ex, ct);
            return;
        }
        sm.BindNotificationClient(client);
        sm.IndexKey = indexKey;
        try
        {
            if (_transcripts is { } transcripts)
            {
                await sm.Console.BindPersistenceAsync(transcripts, indexKey, new TranscriptHeader
                {
                    Command = ConnectionKind.Mosh.ToString(), Cwd = sm.Cwd, DaemonInstanceId = SessionServer.InstanceId,
                }, ct);
                sm.Transcripts = transcripts;
            }
        }
        catch (Exception ex)
        {
            sm.Dispose();
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "sm.connect", ex, ct);
            return;
        }
        if (!_registry.TryPublish(sm, indexKey, client.Id))
        {
            sm.Dispose();
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, "Failed to register session manager", ct);
            return;
        }
        ServerLog.Log($"session-manager {sessionId[..8]} opened {config.ConnectionKey}", "mosh");
        ReleaseIfClientIsGone(client, sm);

        var env = sm.GetEnvironmentInfo();
        await client.WriteResponseAsync(request.Id, new
        {
            sessionManagerId = sessionId,
            cwd = sm.Cwd,
            env = new { user = env.User, hostname = env.Hostname, home = env.Home, platform = env.Platform },
            shell = env.PsVersion,
            reattached = false,
            recoveredHistory = sm.Console.Recovery is not null,
            daemonInstanceId = SessionServer.InstanceId,
            stillRunning = StillRunningWire(),
            predecessorInstanceIds = SessionServer.PredecessorInstanceIds,
        }, ct);
    }
}
