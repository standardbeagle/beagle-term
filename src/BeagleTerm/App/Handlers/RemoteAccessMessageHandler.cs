using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Store;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Settings → Remote access (docs/design/web-client/W3-contract.md §4), in the desktop window: is tailscale
/// here, is the web host running, start it, publish it on the tailnet (<c>tailscale serve</c>, only on the
/// user's click), make a pairing code for the QR, list the paired devices, revoke one.
///
/// <para>
/// The device table is the store's (<see cref="SessionStore.ListWebDevices"/>), shared with the web host on this
/// instance; a revocation goes to a running host over <c>web.sock</c> so its sockets close at once, and is written
/// here directly when no host runs. Replies are <c>remote:*:result</c> / <c>remote:*:error</c>.
/// </para>
/// <para>
/// <b>Web hosts on other computers</b> (DESIGN.md, "Pairing from another computer"): a web host on a computer with
/// no desktop window — a server the window reaches over SSH, a WSL distro — registers with its own session server,
/// and this window, attached there as the user's local window, asks it through that session server
/// (<c>webhost.list</c>, <c>webhost.call</c>):
/// <c>remote:hostWebHosts</c> → <c>{hosts: [{connectionKey, hostLabel, webHosts: [{id, origin}]}]}</c>;
/// <c>remote:hostPairCode {connectionKey, webHostId}</c> → <c>{code, url, expiresAt}</c>;
/// <c>remote:hostDevices {connectionKey, webHostId}</c> and
/// <c>remote:hostRevoke {connectionKey, webHostId, deviceId}</c> and
/// <c>remote:hostSetScope {connectionKey, webHostId, deviceId, scope, enabled}</c> (Full terminal, Start agents,
/// Approve — the same checkboxes as this computer's devices) → <c>{devices}</c>.
/// Approving the phone is the same card as here, raised by that host's session server
/// (<see cref="WebDeviceMessageHandler"/>).
/// </para>
/// </summary>
internal sealed class RemoteAccessMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionStore _store;
    private readonly TailscaleCli _tailscale;
    private readonly WebHostControl _host;
    private readonly HostBridges? _hosts;
    private readonly PhonePagesSwitch _pages;
    private readonly Func<WebHostNote?> _note;

    public RemoteAccessMessageHandler(MessageSender sender, SessionStore store, TailscaleCli? tailscale = null, WebHostControl? host = null,
        HostBridges? hosts = null, Func<WebHostNote?>? note = null, PhonePagesSwitch? pages = null)
    {
        _note = note ?? (() => WebHostKeeper.ForWindow?.Note);
        _sender = sender;
        _store = store;
        _tailscale = tailscale ?? new TailscaleCli();
        _host = host ?? WebHostControl.ForThisInstance();
        _hosts = hosts;
        _pages = pages ?? new PhonePagesSwitch(_tailscale, _host.Running, _host.RestartAsync, PhonePagesChoice.PathFor(BeagleTerm.Utilities.PathSettings.Current));
    }

    /// <summary>Takes back what a removed device gave for hosts that are away (<see cref="GivenMessageHandler.CancelDeviceAsync"/>).</summary>
    public Func<string, Task>? Removed { get; init; }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("remote:status", p => Guard("remote:status", p, StatusAsync));
        register("remote:start", p => Guard("remote:start", p, StartAsync));
        register("remote:serve", p => Guard("remote:serve", p, ServeAsync));
        register("remote:pagesOn", p => Guard("remote:pagesOn", p, PagesOnAsync));
        register("remote:pagesOff", p => Guard("remote:pagesOff", p, PagesOffAsync));
        register("remote:pairCode", p => Guard("remote:pairCode", p, PairCodeAsync));
        register("remote:devices", p => Guard("remote:devices", p, DevicesAsync));
        register("remote:revoke", p => Guard("remote:revoke", p, RevokeAsync));
        register("remote:setFullTerminal", p => Guard("remote:setFullTerminal", p, SetFullTerminalAsync));
        register("remote:setApprove", p => Guard("remote:setApprove", p, SetApproveAsync));
        register("remote:setStartAgents", p => Guard("remote:setStartAgents", p, SetStartAgentsAsync));
        register("remote:setFiles", p => Guard("remote:setFiles", p, SetFilesAsync));
        register("remote:setChats", p => Guard("remote:setChats", p, SetChatsAsync));
        register("remote:testPush", p => Guard("remote:testPush", p, TestPushAsync));
        register("remote:hostWebHosts", p => Guard("remote:hostWebHosts", p, HostWebHostsAsync));
        register("remote:hostPairCode", p => Guard("remote:hostPairCode", p, HostPairCodeAsync));
        register("remote:hostDevices", p => Guard("remote:hostDevices", p, HostDevicesAsync));
        register("remote:hostRevoke", p => Guard("remote:hostRevoke", p, HostRevokeAsync));
        register("remote:hostSetScope", p => Guard("remote:hostSetScope", p, HostSetScopeAsync));
    }

    private async Task Guard(string method, JsonElement payload, Func<string, RequestIds, JsonElement, Task> body)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        try
        {
            await body(method, ids, payload);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[RemoteAccess] {method} failed: {ex}");
            _sender.ReplyError(method, ids, "Remote access is not available right now.");
        }
    }

    private async Task<Dictionary<string, object?>> DescribeAsync(CancellationToken ct)
    {
        var ts = await _tailscale.StatusAsync(ct);
        var host = _host.Running();
        var note = _note();
        var serving = ts.State == "running" && host is not null && await _tailscale.IsServingAsync(host.Port, ct);
        // Published earlier, and nothing answers there now: phones get an error from Tailscale.
        var unanswered = host is null && ts is { State: "running", DnsName: { } name }
            && await _tailscale.ShareAsync(TailscaleCli.ServePort, WebHostControl.StartPort, $"{name}:{TailscaleCli.ServePort}", ct) == TailscaleShare.Ours;
        // Without the app itself on the tailnet no phone gets here to open a page, so there is nothing to offer yet.
        var pages = serving ? await _pages.StateAsync(ts.DnsName!, ct) : null;
        return new Dictionary<string, object?>
        {
            ["pages"] = pages is null ? null : new { state = pages.Name, serving = pages.Serving, port = pages.Port, open = pages.Open, more = pages.More, lost = pages.Lost },
            ["tailscale"] = new { state = ts.State, dnsName = ts.DnsName, serving, unanswered, url = ts.DnsName is null ? null : $"https://{ts.DnsName}:{TailscaleCli.ServePort}/" },
            ["host"] = new { running = host is not null, port = host?.Port, url = host?.Url,
                // Why the host ended by itself and what was done about it (WebHostKeeper); null when it did not.
                note = note?.Text, noteAt = note?.At.ToString("o") },
        };
    }

    private async Task StatusAsync(string method, RequestIds ids, JsonElement _)
        => _sender.Reply(method, ids, await DescribeAsync(CancellationToken.None));

    private async Task StartAsync(string method, RequestIds ids, JsonElement _)
    {
        var ts = await _tailscale.StatusAsync(CancellationToken.None);
        var allow = ts.DnsName is null ? null : $"{ts.DnsName}:{TailscaleCli.ServePort}";
        var (host, error) = await _host.StartAsync(allow, CancellationToken.None);
        if (host is null)
        {
            _sender.ReplyError(method, ids, error ?? "The web host did not start.");
            return;
        }
        _sender.Reply(method, ids, await DescribeAsync(CancellationToken.None));
    }

    private async Task ServeAsync(string method, RequestIds ids, JsonElement _)
    {
        if (_host.Running() is not { } host)
        {
            _sender.ReplyError(method, ids, "Start the web host first.");
            return;
        }
        var ts = await _tailscale.StatusAsync(CancellationToken.None);
        if (ts is not { State: "running", DnsName: { } name })
        {
            _sender.ReplyError(method, ids, ts.State == "missing" ? "Tailscale is not installed." : "Tailscale is not connected.");
            return;
        }
        if (await _tailscale.PublishAsync(name, host.Port, CancellationToken.None) is { } problem)
        {
            _sender.ReplyError(method, ids, problem);
            return;
        }
        _sender.Reply(method, ids, await DescribeAsync(CancellationToken.None));
    }

    /// <summary><c>remote:pagesOn</c>: paired phones may open this computer's localhost pages (<see cref="PhonePagesSwitch"/>).</summary>
    private async Task PagesOnAsync(string method, RequestIds ids, JsonElement _)
    {
        var ts = await _tailscale.StatusAsync(CancellationToken.None);
        var error = ts is { State: "running", DnsName: { } name } ? await _pages.TurnOnAsync(name, CancellationToken.None)
            : ts.State == "missing" ? "Tailscale is not installed." : "Tailscale is not connected.";
        DiagnosticLog.Log($"[RemoteAccess] pages on: {(error is null ? "done" : "not done")}");
        if (error is not null) _sender.ReplyError(method, ids, error);
        else _sender.Reply(method, ids, await DescribeAsync(CancellationToken.None));
    }

    /// <summary><c>remote:pagesOff</c>: no phone opens a page from this computer any more; the one that is open closes.</summary>
    private async Task PagesOffAsync(string method, RequestIds ids, JsonElement _)
    {
        var error = await _pages.TurnOffAsync(CancellationToken.None);
        DiagnosticLog.Log($"[RemoteAccess] pages off: {(error is null ? "done" : "not done")}");
        if (error is not null) _sender.ReplyError(method, ids, error);
        else _sender.Reply(method, ids, await DescribeAsync(CancellationToken.None));
    }

    private async Task PairCodeAsync(string method, RequestIds ids, JsonElement _)
    {
        if (_host.Running() is not { } host)
        {
            _sender.ReplyError(method, ids, "Start the web host first.");
            return;
        }
        if (await _host.CreateCodeAsync(CancellationToken.None) is not { } code)
        {
            _sender.ReplyError(method, ids, "The web host could not make a pairing code (too many open codes?).");
            return;
        }
        // The code goes in the fragment, which a browser never sends: it reaches no proxy or server log.
        var ts = await _tailscale.StatusAsync(CancellationToken.None);
        var origin = ts.DnsName is { } dns ? $"https://{dns}:{TailscaleCli.ServePort}" : $"http://127.0.0.1:{host.Port}";
        _sender.Reply(method, ids, new Dictionary<string, object?>
        {
            ["code"] = code.Code,
            ["url"] = $"{origin}/pair#c={code.Code}",
            ["expiresAt"] = code.ExpiresAt,
        });
    }

    private async Task DevicesAsync(string method, RequestIds ids, JsonElement _)
        => _sender.Reply(method, ids, await DeviceListAsync());

    private async Task<Dictionary<string, object?>> DeviceListAsync()
    {
        var connected = _host.Running() is null ? new Dictionary<string, int>() : await _host.ConnectedAsync(CancellationToken.None);
        var devices = _store.ListWebDevices().Where(d => d.IsActive).Select(d => (Device: d, Push: _store.GetWebPushSubscription(d.Id))).Select(t => new
        {
            id = t.Device.Id,
            label = t.Device.Label,
            fingerprint = t.Device.Fingerprint,
            scopes = t.Device.Scopes,
            createdAt = t.Device.CreatedAt.ToString("o"),
            lastSeenAt = t.Device.LastSeenAt.ToString("o"),
            connected = connected.GetValueOrDefault(t.Device.Id),
            // W6: subscribed / failing (the last send did not land) / none. The endpoint and keys never leave the store.
            push = t.Push?.State ?? "none",
            pushLastOkAt = t.Push?.LastOkAt?.ToString("o"),
            pushLastStatus = t.Push?.LastStatus,
            // Approvals: whether the phone registered its Face ID / fingerprint (the credential itself never leaves the store).
            webauthn = _store.GetWebDeviceCredential(t.Device.Id) is not null,
        }).ToArray();
        return new Dictionary<string, object?> { ["devices"] = devices };
    }

    /// <summary>
    /// <c>remote:testPush {deviceId}</c>: the running web host pushes that device now (no delay). Replies with the device
    /// list (its push state updated by the send) and <c>test: {ok, message}</c> in words the page shows.
    /// </summary>
    private async Task TestPushAsync(string method, RequestIds ids, JsonElement payload)
    {
        var id = payload.TryGetProperty("deviceId", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        if (id is not { Length: > 0 and <= 64 } || _store.GetWebDevice(id) is not { IsActive: true })
        {
            _sender.ReplyError(method, ids, "Which device?");
            return;
        }
        if (_host.Running() is null)
        {
            _sender.ReplyError(method, ids, "Start the web host first: it is what sends notifications.");
            return;
        }
        var reply = await _host.TestPushAsync(id, CancellationToken.None);
        string? Word(string name) => reply is { } r && r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int? status = reply is { } rr && rr.TryGetProperty("status", out var st) && st.TryGetInt32(out var n) ? n : null;
        var (ok, message) = reply is null ? (false, "The web host did not answer.")
            : reply.Value.TryGetProperty("sent", out _) ? (true, "Sent. It should appear on the device in a few seconds.")
            : Word("error") switch
            {
                "not-subscribed" => (false, "This device has not turned on notifications. Tap Enable notifications on the phone."),
                "gone" => (false, "The phone's browser dropped its subscription. Turn notifications on again on the phone."),
                "no-push" => (false, "The web host could not open its push keys; see its log."),
                _ => (false, status is { } code ? $"The push service refused it ({code})." : "The push service could not be reached."),
            };
        DiagnosticLog.Log($"[RemoteAccess] test push to {id}: {(ok ? "sent" : Word("error") ?? "no answer")}");
        var list = await DeviceListAsync();
        list["test"] = new { ok, message };
        _sender.Reply(method, ids, list);
    }

    /// <summary>
    /// <c>remote:setFullTerminal {deviceId, enabled}</c>: turns a device's Full terminal scope (typing into plain
    /// shells) on or off. Written to the device row, then a running host is told to give the device's open sockets
    /// the new scopes at once (<c>device.rescope</c>); a host that could not be told picks it up on its next sweep.
    /// </summary>
    private Task SetFullTerminalAsync(string method, RequestIds ids, JsonElement payload) =>
        SetScopeAsync(method, ids, payload, FullTerminalScope, "full terminal");

    /// <summary>The device scope for typing into plain shells (the web host's <c>DeviceGate.Terminal</c>).</summary>
    internal const string FullTerminalScope = "terminal";

    /// <summary>The device scope for answering consent cards with WebAuthn (the web host's <c>DeviceGate.Approve</c>).</summary>
    internal const string ApproveScope = "approve";

    /// <summary>
    /// <c>remote:setApprove {deviceId, enabled}</c>: turns a device's approve scope (answering a consent card from the
    /// phone, each answer verified there with Face ID or a fingerprint) on or off. The web host re-reads the device row
    /// on every consent request, so a revoked scope refuses the very next one; open sockets are told too.
    /// </summary>
    private Task SetApproveAsync(string method, RequestIds ids, JsonElement payload) =>
        SetScopeAsync(method, ids, payload, ApproveScope, "approve");

    /// <summary>The device scope for queueing new agent sessions in a project (the web host's <c>DeviceGate.Agents</c>).</summary>
    internal const string StartAgentsScope = "agents";

    /// <summary>
    /// <c>remote:setStartAgents {deviceId, enabled}</c>: turns a device's Start agents scope (queueing a claude or agy
    /// session in a project through its host's backlog, and moving what waits there) on or off, the same way as Full terminal.
    /// </summary>
    private Task SetStartAgentsAsync(string method, RequestIds ids, JsonElement payload) =>
        SetScopeAsync(method, ids, payload, StartAgentsScope, "start agents");

    /// <summary>The device scope for putting files on a terminal's host and saving them from it (the web host's <c>DeviceGate.Files</c>).</summary>
    internal const string FilesScope = "files";

    /// <summary>
    /// <c>remote:setFiles {deviceId, enabled}</c>: turns a device's Transfer files scope (attach a file to a terminal's
    /// host, save a file from it) on or off, the same way as Full terminal. Off until the user turns it on.
    /// </summary>
    private Task SetFilesAsync(string method, RequestIds ids, JsonElement payload) =>
        SetScopeAsync(method, ids, payload, FilesScope, "transfer files");

    /// <summary>The device scope for the /acp agent chats (the web host's <c>DeviceGate.Chats</c>).</summary>
    internal const string ChatsScope = "chats";

    /// <summary>
    /// <c>remote:setChats {deviceId, enabled}</c>: turns a device's Agent chats scope (see and take part in the /acp
    /// chats: prompts, Stop, permission answers, settings) on or off, the same way as Full terminal. Off until the user
    /// turns it on. Starting a chat from the phone needs Start agents as well.
    /// </summary>
    private Task SetChatsAsync(string method, RequestIds ids, JsonElement payload) =>
        SetScopeAsync(method, ids, payload, ChatsScope, "agent chats");

    private async Task SetScopeAsync(string method, RequestIds ids, JsonElement payload, string scope, string what)
    {
        var id = payload.TryGetProperty("deviceId", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        var enabled = payload.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True;
        if (id is not { Length: > 0 and <= 64 } || _store.GetWebDevice(id) is not { IsActive: true } device)
        {
            _sender.ReplyError(method, ids, "Which device?");
            return;
        }
        var scopes = device.Scopes.Where(s => s != scope).ToList();
        if (enabled) scopes.Add(scope);
        _store.SetWebDeviceScopes(id, scopes);
        if (_host.Running() is not null) await _host.RescopeAsync(id, CancellationToken.None);
        DiagnosticLog.Log($"[RemoteAccess] {what} {(enabled ? "on" : "off")} for {id}");
        _sender.Reply(method, ids, await DeviceListAsync());
    }

    private async Task RevokeAsync(string method, RequestIds ids, JsonElement payload)
    {
        var id = payload.TryGetProperty("deviceId", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        if (id is not { Length: > 0 and <= 64 })
        {
            _sender.ReplyError(method, ids, "Which device?");
            return;
        }
        // A running host revokes AND closes the device's sockets; without one, the row is the whole record.
        if (_host.Running() is null || !await _host.RevokeAsync(id, CancellationToken.None))
        {
            _store.RevokeWebDevice(id, DateTime.UtcNow);
            // The web host does this for a device it removes; with none running, what the device gave would still be handed over.
            if (Removed is { } removed) await removed(id);
        }
        DiagnosticLog.Log($"[RemoteAccess] revoked {id}");
        _sender.Reply(method, ids, await DeviceListAsync());
    }

    // ---- web hosts on other computers ------------------------------------------------------------

    /// <summary>
    /// <c>remote:hostWebHosts</c>: every attached host's registered web hosts. A host that cannot say (gone, or a
    /// session server from before pairing from another computer) is left out, never an error.
    /// </summary>
    private async Task HostWebHostsAsync(string method, RequestIds ids, JsonElement _)
    {
        var hosts = _hosts?.OtherComputers() ?? [];
        var asks = hosts.Select(async h =>
        {
            try
            {
                var response = await h.Bridge.SendRequestAsync("webhost.list", WindowDeclaration.Local.Params(), CancellationToken.None);
                if (response.Error is not null || response.Result is not { ValueKind: JsonValueKind.Object } r
                    || !r.TryGetProperty("webHosts", out var list) || list.ValueKind != JsonValueKind.Array)
                    return null;
                var webHosts = list.EnumerateArray().Take(8)
                    .Select(e => (Id: Str(e, "id"), Origin: OriginOf(Str(e, "origin"))))
                    .Where(w => w.Id is { Length: > 0 and <= 64 } && w.Origin is not null)
                    .Select(w => (object)new { id = w.Id, origin = w.Origin })
                    .ToArray();
                return webHosts.Length == 0 ? null : (object)new { connectionKey = h.ConnectionKey, hostLabel = h.HostLabel, webHosts };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                DiagnosticLog.Log($"[RemoteAccess] webhost.list on {h.ConnectionKey} failed: {ex.GetType().Name}");
                return null;
            }
        }).ToArray();
        var found = (await Task.WhenAll(asks)).Where(x => x is not null).ToArray();
        _sender.Reply(method, ids, new Dictionary<string, object?> { ["hosts"] = found });
    }

    /// <summary>
    /// <c>remote:hostPairCode {connectionKey, webHostId}</c>: a pairing code from that computer's web host. The QR's
    /// address is built here from the origin the web host registered (checked again) and the code (checked to be one),
    /// with the code in the fragment, as for this computer's.
    /// </summary>
    private async Task HostPairCodeAsync(string method, RequestIds ids, JsonElement payload)
    {
        if (await CallAsync(method, ids, payload, "code.create") is not { } reply) return;
        var code = Str(reply.Result, "code");
        if (Str(reply.Result, "error") == "too-many-codes")
        {
            _sender.ReplyError(method, ids, "That web host could not make a pairing code (too many open codes?).");
            return;
        }
        if (code is null || !PairingCodeShape.IsMatch(code) || Str(reply.Result, "expiresAt") is not { } expiresAt)
        {
            _sender.ReplyError(method, ids, "That web host did not make a pairing code.");
            return;
        }
        _sender.Reply(method, ids, new Dictionary<string, object?>
        {
            ["code"] = code,
            ["url"] = $"{reply.Origin}/pair#c={code}",
            ["expiresAt"] = expiresAt,
        });
    }

    /// <summary><c>remote:hostDevices {connectionKey, webHostId}</c>: the devices paired with that computer's web host.</summary>
    private async Task HostDevicesAsync(string method, RequestIds ids, JsonElement payload)
    {
        if (await CallAsync(method, ids, payload, "devices.list") is not { } reply) return;
        // An error in place of a list is not an empty list: that would read as "no devices", i.e. as all revoked.
        if (!HasDeviceList(reply.Result))
        {
            _sender.ReplyError(method, ids, "That web host did not answer.");
            return;
        }
        _sender.Reply(method, ids, new Dictionary<string, object?> { ["devices"] = RemoteDevices(reply.Result) });
    }

    /// <summary>
    /// <c>remote:hostRevoke {connectionKey, webHostId, deviceId}</c>: that web host revokes the device and closes its
    /// sockets at once. Replies <c>{revoked, devices?}</c> when the device is revoked and an error when that is not
    /// known, whatever happens to the calls on the way: a reply that was lost or late says nothing about whether the
    /// web host revoked, and a list that cannot be read afterwards takes nothing back from a revoke it confirmed.
    /// </summary>
    private async Task HostRevokeAsync(string method, RequestIds ids, JsonElement payload)
    {
        var deviceId = Str(payload, "deviceId");
        if (deviceId is not { Length: > 0 and <= 64 })
        {
            _sender.ReplyError(method, ids, "Which device?");
            return;
        }
        var revoke = await TryCallAsync(payload, "device.revoke", deviceId);
        if (revoke.NotAsked is { } refused)
        {
            _sender.ReplyError(method, ids, refused);
            return;
        }
        // revoked: false is confirmation too: the web host has no active device by that id.
        var confirmed = revoke.Reply?.Result is { } result && result.TryGetProperty("revoked", out var r)
            && r.ValueKind is JsonValueKind.True or JsonValueKind.False;

        var list = (await TryCallAsync(payload, "devices.list")).Reply is { } l && HasDeviceList(l.Result) ? l.Result : (JsonElement?)null;
        // Unconfirmed, a whole list without the device still proves it. A full page proves nothing about the rest.
        if (!confirmed && !(list is { } seen && seen.GetProperty("devices").GetArrayLength() < MaxListedDevices && !Lists(seen, deviceId)))
        {
            _sender.ReplyError(method, ids, "That web host did not confirm that the device was revoked. Check the list and try again.");
            return;
        }
        DiagnosticLog.Log($"[RemoteAccess] revoked {deviceId} on a web host on {Str(payload, "connectionKey")}");
        var reply = new Dictionary<string, object?> { ["revoked"] = deviceId };
        if (list is { } devices) reply["devices"] = RemoteDevices(devices);
        _sender.Reply(method, ids, reply);
    }

    /// <summary>The scopes <c>remote:hostSetScope</c> turns on or off: the three this computer's devices have checkboxes for.</summary>
    private static readonly string[] HostSettableScopes = [FullTerminalScope, StartAgentsScope, FilesScope, ChatsScope, ApproveScope];

    /// <summary>
    /// <c>remote:hostSetScope {connectionKey, webHostId, deviceId, scope, enabled}</c>: that web host turns one of
    /// Full terminal, Start agents or Approve on or off for a device paired with it, and gives the device's open
    /// sockets the new scopes at once; the reply is its device list afterwards. Only a local window reaches it there.
    /// As with a revoke, a lost or late reply is settled by reading the list, never reported as a refusal.
    /// </summary>
    private async Task HostSetScopeAsync(string method, RequestIds ids, JsonElement payload)
    {
        var deviceId = Str(payload, "deviceId");
        var scope = Str(payload, "scope");
        var enabled = payload.TryGetProperty("enabled", out var e) ? e.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => (bool?)null,
        } : null;
        if (deviceId is not { Length: > 0 and <= 64 } || scope is null || !HostSettableScopes.Contains(scope) || enabled is null)
        {
            _sender.ReplyError(method, ids, "Which device, and which setting?");
            return;
        }
        var set = await TryCallAsync(payload, "device.setScope", deviceId,
            new Dictionary<string, object?> { ["scope"] = scope, ["enabled"] = enabled });
        if (set.NotAsked is { } refused)
        {
            _sender.ReplyError(method, ids, refused);
            return;
        }
        var list = set.Reply is { } answer && HasDeviceList(answer.Result) ? answer.Result : (JsonElement?)null;
        if (list is null && set.Reply is { } said && Str(said.Result, "error") == "no-device")
        {
            _sender.ReplyError(method, ids, "That device is not paired with that web host any more.");
            return;
        }
        if (list is null && (await TryCallAsync(payload, "devices.list")).Reply is { } l && HasDeviceList(l.Result)
            && HasScope(l.Result, deviceId, scope) == enabled)
            list = l.Result;
        if (list is not { } devices)
        {
            _sender.ReplyError(method, ids, "That web host did not confirm the change. Check the list and try again.");
            return;
        }
        DiagnosticLog.Log($"[RemoteAccess] {scope} {(enabled.Value ? "on" : "off")} for {deviceId} on a web host on {Str(payload, "connectionKey")}");
        _sender.Reply(method, ids, new Dictionary<string, object?> { ["devices"] = RemoteDevices(devices) });
    }

    private static bool HasDeviceList(JsonElement result) =>
        result.TryGetProperty("devices", out var list) && list.ValueKind == JsonValueKind.Array;

    private static bool Lists(JsonElement result, string deviceId) =>
        result.GetProperty("devices").EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object && Str(e, "id") == deviceId);

    /// <summary>Whether the listed device has the scope; null when the list does not have the device.</summary>
    private static bool? HasScope(JsonElement result, string deviceId, string scope)
    {
        foreach (var e in result.GetProperty("devices").EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || Str(e, "id") != deviceId) continue;
            return e.TryGetProperty("scopes", out var scopes) && scopes.ValueKind == JsonValueKind.Array
                && scopes.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == scope);
        }
        return null;
    }

    private sealed record HostCallReply(string Origin, JsonElement Result);

    /// <summary>
    /// What became of one <c>webhost.call</c>: the web host's <see cref="Reply"/>, or the error to show. With
    /// <see cref="NotAsked"/> the web host never got the request; with only <see cref="NoReply"/> it may have, and
    /// may have done it.
    /// </summary>
    private sealed record HostCall(HostCallReply? Reply = null, string? NotAsked = null, string? NoReply = null);

    /// <summary><see cref="TryCallAsync"/>, replying the error itself and returning null when there is no answer.</summary>
    private async Task<HostCallReply?> CallAsync(string method, RequestIds ids, JsonElement payload, string op)
    {
        var call = await TryCallAsync(payload, op);
        if (call.Reply is null) _sender.ReplyError(method, ids, call.NotAsked ?? call.NoReply!);
        return call.Reply;
    }

    /// <summary>
    /// One <c>webhost.call</c> to the web host <c>webHostId</c> registered on the host <c>connectionKey</c>, as this
    /// (local) window.
    /// </summary>
    private async Task<HostCall> TryCallAsync(JsonElement payload, string op, string? deviceId = null,
        IReadOnlyDictionary<string, object?>? extra = null)
    {
        var connectionKey = Str(payload, "connectionKey");
        var webHostId = Str(payload, "webHostId");
        if (connectionKey is null || webHostId is not { Length: > 0 and <= 64 })
        {
            return new(NotAsked: "Which web host?");
        }
        if (_hosts?.Get(connectionKey) is not { } host)
        {
            return new(NotAsked: "That computer is not connected.");
        }
        var args = WindowDeclaration.Local.Into(new Dictionary<string, object?> { ["id"] = webHostId, ["op"] = op });
        if (deviceId is not null) args["deviceId"] = deviceId;
        if (extra is not null) foreach (var (k, v) in extra) args[k] = v;
        JsonRpcResponse response;
        try
        {
            response = await host.Bridge.SendRequestAsync("webhost.call", args, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Sent or not is not known: the connection may have gone after the request did.
            DiagnosticLog.Log($"[RemoteAccess] webhost.call {op} on {connectionKey} failed: {ex.GetType().Name}");
            return new(NoReply: "That computer could not reach its web host.");
        }
        if (response.Error is { } error)
        {
            var reason = error.Data is { ValueKind: JsonValueKind.Object } d ? Str(d, "reason") : null;
            return reason switch
            {
                "no-web-host" => new(NotAsked: "That web host is not running any more."),
                "busy" => new(NotAsked: "That web host is busy. Try again."),
                "no-answer" => new(NoReply: "That web host did not answer."),
                _ => new(NoReply: "That computer could not reach its web host."),
            };
        }
        if (response.Result is not { ValueKind: JsonValueKind.Object } result
            || OriginOf(Str(result, "origin")) is not { } origin
            || !result.TryGetProperty("result", out var inner) || inner.ValueKind != JsonValueKind.Object)
            return new(NoReply: "That web host did not answer.");
        return new(Reply: new HostCallReply(origin, inner.Clone()));
    }

    /// <summary>The most devices a web host lists (<c>devices.list</c>) and the page is sent.</summary>
    private const int MaxListedDevices = 64;

    /// <summary>Only the fields Settings shows, re-read rather than passed through.</summary>
    private static object[] RemoteDevices(JsonElement result)
    {
        if (!result.TryGetProperty("devices", out var list) || list.ValueKind != JsonValueKind.Array) return [];
        return list.EnumerateArray().Take(MaxListedDevices)
            .Where(e => e.ValueKind == JsonValueKind.Object && Str(e, "id") is { Length: > 0 and <= 64 })
            .Select(e => (object)new
            {
                id = Str(e, "id"),
                label = Str(e, "label") ?? "A device",
                fingerprint = Str(e, "fingerprint") ?? "",
                scopes = e.TryGetProperty("scopes", out var sc) && sc.ValueKind == JsonValueKind.Array
                    ? sc.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).Take(8).ToArray()
                    : [],
                createdAt = Str(e, "createdAt"),
                lastSeenAt = Str(e, "lastSeenAt"),
                connected = e.TryGetProperty("connected", out var c) && c.TryGetInt32(out var n) ? n : 0,
            })
            .ToArray();
    }

    /// <summary>A pairing code: 26 characters of lowercase Crockford base32 (W3-contract.md §2.1).</summary>
    private static readonly Regex PairingCodeShape = new("^[0-9a-hjkmnp-tv-z]{26}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// An origin a QR code may point at: <c>https://</c> a DNS name (and a port), or <c>http://127.0.0.1:port</c> —
    /// the session server's own rule (<c>WebDeviceRpcHandler.NormalizeOrigin</c>), checked again on this side of the
    /// wire. Null for anything else.
    /// </summary>
    internal static string? OriginOf(string? s)
    {
        if (s is null || s.Length > 300 || !Uri.TryCreate(s, UriKind.Absolute, out var u)) return null;
        if (u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0 || u.AbsolutePath != "/") return null;
        if (u.Scheme == Uri.UriSchemeHttps && u.HostNameType == UriHostNameType.Dns && u.Host.Contains('.'))
            return u.IsDefaultPort ? $"https://{u.Host}" : $"https://{u.Host}:{u.Port}";
        if (u.Scheme == Uri.UriSchemeHttp && u.Host == "127.0.0.1" && !u.IsDefaultPort)
            return $"http://127.0.0.1:{u.Port}";
        return null;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
