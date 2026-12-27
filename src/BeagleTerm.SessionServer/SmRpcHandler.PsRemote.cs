using System.Management.Automation;
using System.Security;
using System.Text.Json;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.PsRemote;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>sm.connect</c> for a <c>psremote://</c> URI, and <c>sm.remoteSessions</c>: a session manager
/// whose console runs in a PowerShell remoting runspace on another host, opened and owned by this
/// daemon (see <see cref="PsRemoteChannel"/>).
/// </summary>
internal sealed partial class SmRpcHandler
{
    /// <summary>
    /// Where WinRM session ids are kept across a daemon restart (<see cref="PsRemoteLedger"/>). Null
    /// for an in-process test daemon that did not ask for one: every connect then opens anew.
    /// </summary>
    internal PsRemoteLedger? RemoteLedger { get; set; }

    /// <summary>
    /// A BeagleTerm secret's value for a remoting credential, by name, for any of the given host
    /// keys (the vault's explicit-scope rule). Null: no vault (a test daemon or a remote daemon).
    /// </summary>
    internal Func<string, IReadOnlyList<string>, string?>? RemoteSecret { get; set; }

    /// <summary>Test seam: opens the channel. Production: <see cref="PsRemoteChannel.OpenAsync"/>.</summary>
    internal Func<PsRemoteTransportConfig, PSCredential?, string, Guid?, CancellationToken, Task<PsRemoteChannel>> OpenRemote { get; set; }
        = (config, credential, name, reattachTo, ct) => PsRemoteChannel.OpenAsync(config, credential, name, reattachTo, ct);

    /// <summary>Test seam: how a session taken over from another server reaches its host.</summary>
    internal PsRemoteDialer RemoteDialer { get; set; } = PsRemoteDialer.Real;

    /// <summary>
    /// The remote session of <paramref name="handed"/>, which an earlier server had open: known, not connected
    /// (<see cref="PsRemoteChannel.IsWaiting"/>). Null when its address can't be read; it must never become a session of this
    /// computer, where a command typed for the other one would run.
    /// </summary>
    private SessionManagerInstance? WaitingSessionOf(LiveUpgrade.HandedManager handed)
    {
        PsRemoteTransportConfig? config = null;
        try { config = TransportConfig.Parse(handed.ConnectionUri ?? "") as PsRemoteTransportConfig; }
        catch (ArgumentException) { }
        if (config is null)
        {
            ServerLog.Log($"live-upgrade: the address of remote session {handed.Id[..Math.Min(8, handed.Id.Length)]} could not be read; it is not rebuilt");
            return null;
        }
        var channel = PsRemoteChannel.Waiting(config, handed.Cwd, $"psremote-{handed.Id[..Math.Min(8, handed.Id.Length)]}", RemoteDialer);
        try
        {
            return new SessionManagerInstance(handed.Id, HandoverClientId, channel, handed.ConnectionUri!)
            {
                RemoteSessionReplaced = id => { if (handed.IndexKey is { } key) RemoteLedger?.Record(key, id); },
            };
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Connects a session that waits (<see cref="SessionManagerInstance.WaitingFor"/>) with this connect's sign-in, under its
    /// key's lock. False when the client has been answered why not; the session then waits on, with its terminals.
    /// </summary>
    private async Task<bool> ConnectWaitingAsync(ServerClient client, JsonRpcRequest request, SessionManagerInstance sm,
        ConnectionKind kind, string uri, CancellationToken ct)
    {
        var config = sm.Remote!.Config;
        // The password was typed for the address in the request. The session's own is the one an earlier server had, and
        // a tab whose connection was changed since then must not send it there.
        if (kind != ConnectionKind.PsRemote || !IsAddressOf(config, uri))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"This tab still has a session on {config.HostLabel}, and its connection was changed since. Nothing was sent. " +
                "Close the tab to end that session, then connect again.", ct);
            return false;
        }
        PSCredential? credential;
        try { credential = ResolveCredential(config, request.GetParam("credential")); }
        catch (PsRemoteException ex)
        {
            await AnswerNoCredentialAsync(client, request, config, ex, ct);
            return false;
        }
        try
        {
            await sm.ConnectWaitingAsync(credential, sm.IndexKey is { } key ? RemoteLedger?.Lookup(key) : null, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await AnswerNotConnectedAsync(client, request, config, ex, ct);
            return false;
        }
    }

    /// <summary>Whether <paramref name="uri"/> is the same connection: host, port, user, and how the host is checked.</summary>
    private static bool IsAddressOf(PsRemoteTransportConfig config, string uri)
    {
        try { return TransportConfig.Parse(uri) is PsRemoteTransportConfig asked && string.Equals(asked.Uri, config.Uri, StringComparison.Ordinal); }
        catch (ArgumentException) { return false; }
    }

    // Only a prompted credential is the GUI's to supply; a missing secret is the user's to fix.
    private static Task AnswerNoCredentialAsync(ServerClient client, JsonRpcRequest request, PsRemoteTransportConfig config,
        PsRemoteException ex, CancellationToken ct) =>
        client.WriteErrorAsync(request.Id,
            config.Credential == PsRemoteCredentialKind.Prompt ? JsonRpcProtocol.CredentialRequired : JsonRpcProtocol.InvalidParams,
            ex.Message, CredentialData(config, ex.Reason), ct);

    private static async Task AnswerNotConnectedAsync(ServerClient client, JsonRpcRequest request, PsRemoteTransportConfig config,
        Exception failure, CancellationToken ct)
    {
        if (failure is not PsRemoteException ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "sm.connect", failure, ct);
            return;
        }
        ServerLog.Log($"psremote: connect to {config.ConnectionKey} failed: {ex.Reason} {ex.Detail}", "psremote");
        // A refused prompted credential is asked for again; anything else is the answer.
        var code = ex.Reason == PsRemoteFailure.AuthFailed && config.Credential == PsRemoteCredentialKind.Prompt
            ? JsonRpcProtocol.CredentialRequired
            : JsonRpcProtocol.InternalError;
        await client.WriteErrorAsync(request.Id, code, ex.Message, CredentialData(config, ex.Reason, ex.Setup), ct);
    }

    private async Task ConnectRemoteAsync(ServerClient client, JsonRpcRequest request, string indexKey,
        string connectionUri, CancellationToken ct)
    {
        PsRemoteTransportConfig config;
        try
        {
            config = TransportConfig.Parse(connectionUri) as PsRemoteTransportConfig
                ?? throw new ArgumentException("Not a psremote:// URI");
        }
        catch (ArgumentException ex)
        {
            // Our own parser's messages: they name the option, never a value that could be secret
            // (a credential is never part of the URI).
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, ex.Message, ct);
            return;
        }

        PSCredential? credential;
        try
        {
            credential = ResolveCredential(config, request.GetParam("credential"));
        }
        catch (PsRemoteException ex)
        {
            await AnswerNoCredentialAsync(client, request, config, ex, ct);
            return;
        }

        var sessionId = Guid.NewGuid().ToString("N");
        PsRemoteChannel channel;
        try
        {
            channel = await OpenRemote(config, credential, $"psremote-{sessionId[..8]}",
                config.EffectiveTransport == PsRemoteTransport.WSMan ? RemoteLedger?.Lookup(indexKey) : null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await AnswerNotConnectedAsync(client, request, config, ex, ct);
            return;
        }

        SessionManagerInstance sm;
        try
        {
            sm = new SessionManagerInstance(sessionId, client.Id, channel, connectionUri);
        }
        catch (Exception ex)
        {
            channel.Dispose();
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "sm.connect", ex, ct);
            return;
        }
        sm.BindNotificationClient(client);
        sm.IndexKey = indexKey;
        sm.RemoteSessionReplaced = id => RemoteLedger?.Record(indexKey, id);

        if (_transcripts is { } transcripts)
        {
            try
            {
                await sm.Console.BindPersistenceAsync(transcripts, indexKey, new TranscriptHeader
                {
                    Command = ConnectionKind.PsRemote.ToString(),
                    Cwd = sm.Cwd,
                    DaemonInstanceId = SessionServer.InstanceId,
                }, ct);
                sm.Transcripts = transcripts;
            }
            catch (Exception ex)
            {
                try { sm.Dispose(); } catch { }
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "sm.connect", ex, ct);
                return;
            }
        }

        if (!_registry.TryPublish(sm, indexKey, client.Id))
        {
            sm.Dispose();
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                "Failed to register session manager", ct);
            return;
        }

        if (channel.CanReattach) RemoteLedger?.Record(indexKey, channel.InstanceId);

        var restricted = channel.Endpoint.IsRestricted;
        var lost = channel.ReplacedLostSession
            ? SessionManagerInstance.DescribeRecovery(PsRemoteRecovery.Reopened, config.HostLabel) : null;
        sm.KeepRemoteLoss(lost);
        sm.Console.AppendSystem(new
        {
            @event = channel.Reattached ? "psremote-reattached" : lost is not null ? "psremote-reopened" : "psremote-opened",
            host = config.HostLabel,
            transport = PsRemoteTransportConfig.TransportName(config.EffectiveTransport),
            endpoint = config.ConfigurationName,
            restricted,
            keptForSeconds = channel.IdleLimit?.GrantedSeconds,
            reason = lost ?? (channel.Reattached
                ? $"picked the disconnected PowerShell session on {config.HostLabel} back up; its state is intact"
                : $"opened a PowerShell remoting session on {config.HostLabel}" +
                  (restricted ? $" (restricted endpoint {config.ConfigurationName}: only the commands it exposes run)" : "")),
        });
        if (channel.TakeResumedCommand() is { } running)
            _ = sm.DrainResumedCommandAsync(running);

        ReleaseIfClientIsGone(client, sm);

        var info = sm.GetEnvironmentInfo();
        var told = sm.TakeRemoteLoss();
        await client.WriteResponseAsync(request.Id, new
        {
            sessionManagerId = sessionId,
            cwd = sm.Cwd,
            env = new { user = info.User, hostname = info.Hostname, home = info.Home, platform = info.Platform },
            shell = info.PsVersion,
            reattached = false,
            recoveredHistory = sm.Console.Recovery is not null,
            psRemote = RemoteWire(sm, told),
            daemonInstanceId = SessionServer.InstanceId,
            // As every other connect's answer: a window judges its other sessions on this computer by them.
            stillRunning = StillRunningWire(),
            predecessorInstanceIds = SessionServer.PredecessorInstanceIds
        }, ct);
        if (client.IsFaulted) sm.KeepRemoteLoss(told);
    }

    /// <summary>
    /// <c>psRemote</c> of every reply that hands a window a session manager: what the remote session is, and what it
    /// lost (<paramref name="lost"/>). Null for a session on this computer.
    /// </summary>
    private static object? RemoteWire(SessionManagerInstance sm, string? lost)
    {
        if (sm.Remote is not { } channel) return null;
        var config = channel.Config;
        var restricted = channel.Endpoint.IsRestricted;
        var idle = channel.IdleLimit;
        return new
        {
            connectionKey = config.ConnectionKey,
            transport = PsRemoteTransportConfig.TransportName(config.EffectiveTransport),
            endpoint = config.ConfigurationName,
            restricted,
            reattachedSession = channel.Reattached,
            insecureCertificate = config.SkipsCertificateChecks,
            instanceId = channel.CanReattach ? channel.InstanceId.ToString("D") : null,
            lost,
            // What the host granted, in words, and what its administrator would do to allow more.
            idleLimit = idle is null ? null : new
            {
                grantedSeconds = idle.GrantedSeconds,
                askedSeconds = idle.AskedSeconds,
                capped = idle.Capped,
                sentence = idle.Sentence(config.HostLabel),
                raise = idle.Capped ? PsRemoteWinRm.LongerSessions(config, restricted).ForClient() : null,
            },
        };
    }

    /// <summary>
    /// The credential a connect presents: none (single sign-on / SSH keys), the named secret, or the
    /// one the GUI prompted for. Throws <see cref="PsRemoteException"/> naming what is missing.
    /// The password is held only as a <see cref="SecureString"/> from here on.
    /// </summary>
    internal PSCredential? ResolveCredential(PsRemoteTransportConfig config, JsonElement? supplied)
    {
        switch (config.Credential)
        {
            case PsRemoteCredentialKind.Default:
                return null;

            case PsRemoteCredentialKind.Secret:
            {
                var value = RemoteSecret?.Invoke(config.CredentialSecret!, SecretKeysFor(config));
                if (value is null)
                    throw new PsRemoteException(PsRemoteFailure.CredentialRequired,
                        $"The BeagleTerm secret '{config.CredentialSecret}' is missing, or is not scoped to " +
                        $"{config.HostLabel}. Scope it to host:psremote:{config.Hostname} (or this connection's key) " +
                        "in Settings > Secrets.");
                return new PSCredential(UserFor(config, null), ToSecure(value));
            }

            default:
            {
                string? password = null, user = null;
                if (supplied is { ValueKind: JsonValueKind.Object } c)
                {
                    if (c.TryGetProperty("password", out var p) && p.ValueKind == JsonValueKind.String) password = p.GetString();
                    if (c.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.String) user = u.GetString();
                }
                if (string.IsNullOrEmpty(password))
                    throw new PsRemoteException(PsRemoteFailure.CredentialRequired,
                        $"PowerShell remoting to {config.HostLabel} needs the password for {UserFor(config, user)}.");
                return new PSCredential(UserFor(config, user), ToSecure(password));
            }
        }
    }

    /// <summary>
    /// The keys a credential secret may be scoped to: the connection's exact key, or the shorter
    /// <c>psremote:&lt;host&gt;</c> that every profile for that host shares.
    /// </summary>
    internal static IReadOnlyList<string> SecretKeysFor(PsRemoteTransportConfig config) =>
        [config.ConnectionKey!, $"{PsRemoteTransportConfig.Scheme}:{config.Hostname}"];

    private static string UserFor(PsRemoteTransportConfig config, string? supplied) =>
        !string.IsNullOrEmpty(supplied) ? supplied
        : config.Username ?? Environment.UserName;

    private static SecureString ToSecure(string value)
    {
        var secure = new SecureString();
        foreach (var ch in value) secure.AppendChar(ch);
        secure.MakeReadOnly();
        return secure;
    }

    /// <summary>What the GUI needs to prompt: the host, the user, and why. Never a secret.</summary>
    private static object CredentialData(PsRemoteTransportConfig config, PsRemoteFailure reason, HostSetupProblem? setup = null) => new
    {
        reason = reason.ToString(),
        connectionKey = config.ConnectionKey,
        host = config.HostLabel,
        user = config.Username,
        setup = setup?.ForClient(),
    };

    /// <summary>
    /// <c>sm.reconnect {sessionManagerId}</c>: the user pressed Reconnect on a session whose remote link this daemon
    /// holds. Answers the link's state, and <c>sm.connectionState</c> reports what comes of it. It takes no credential:
    /// what was refused is not sent again.
    /// </summary>
    private Task HandleSmReconnect(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        AnswerWithLinkAsync(client, request, "reconnect", sm => sm.RetryRemoteNow(), ct);

    /// <summary>
    /// <c>sm.cancelReconnect {sessionManagerId}</c>: the user no longer wants that link tried. Answers the link's state as
    /// <c>sm.reconnect</c> does. A try already on its way may still bring the link back.
    /// </summary>
    private Task HandleSmCancelReconnect(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        AnswerWithLinkAsync(client, request, "cancel", sm => sm.StopRetryingRemote(), ct);

    private async Task AnswerWithLinkAsync(ServerClient client, JsonRpcRequest request, string verb,
        Func<SessionManagerInstance, PsRemote.RemoteLinkReport> act, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var id = request.GetStringParam("sessionManagerId");
        if (string.IsNullOrEmpty(id) || !_registry.TryGet(id, out var sm))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Unknown session manager; nothing to {verb}", ct);
            return;
        }
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, LiveHolderOf(sm), ct)) return;
        var link = act(sm);
        await client.WriteResponseAsync(request.Id, new { sessionManagerId = sm.Id, state = link.State, error = link.Error }, ct);
    }

    /// <summary>
    /// <c>sm.remoteSessions {uri, credential?}</c>: the PowerShell sessions this user has on the
    /// URI's host (WSMan), connected or disconnected, including ones started outside BeagleTerm —
    /// each with the <c>psremote://…&amp;session=&lt;id&gt;</c> URI that attaches to it.
    /// </summary>
    private async Task HandleSmRemoteSessions(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        PsRemoteTransportConfig config;
        try
        {
            config = TransportConfig.Parse(request.GetStringParam("uri") ?? "") as PsRemoteTransportConfig
                ?? throw new ArgumentException("uri must be a psremote:// URI");
        }
        catch (ArgumentException ex)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, ex.Message, ct);
            return;
        }

        try
        {
            var credential = ResolveCredential(config, request.GetParam("credential"));
            var sessions = await PsRemoteConnector.ListDisconnectedAsync(config, credential, ct);
            await client.ReplyAsync(request, new
            {
                host = config.HostLabel,
                sessions = sessions.Select(s => new
                {
                    instanceId = s.InstanceId.ToString("D"),
                    name = s.Name,
                    state = s.State,
                    availability = s.Availability,
                    configurationName = s.ConfigurationName,
                    computerName = s.ComputerName,
                    keptFor = s.KeptForSeconds is { } kept ? PsRemoteIdleLimit.Duration(kept) : null,
                    uri = (config with { SessionInstanceId = s.InstanceId }).Uri,
                }).ToList(),
            }, ct);
        }
        catch (PsRemoteException ex)
        {
            ServerLog.Log($"psremote: listing sessions on {config.ConnectionKey} failed: {ex.Reason} {ex.Detail}", "psremote");
            await client.ReplyErrorAsync(request,
                config.Credential == PsRemoteCredentialKind.Prompt
                    && ex.Reason is PsRemoteFailure.CredentialRequired or PsRemoteFailure.AuthFailed
                    ? JsonRpcProtocol.CredentialRequired : JsonRpcProtocol.InternalError,
                ex.Message, CredentialData(config, ex.Reason), ct);
        }
    }
}
