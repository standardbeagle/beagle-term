using System.Text.Json;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Store;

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
/// </summary>
internal sealed class RemoteAccessMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionStore _store;
    private readonly TailscaleCli _tailscale;
    private readonly WebHostControl _host;

    public RemoteAccessMessageHandler(MessageSender sender, SessionStore store, TailscaleCli? tailscale = null, WebHostControl? host = null)
    {
        _sender = sender;
        _store = store;
        _tailscale = tailscale ?? new TailscaleCli();
        _host = host ?? WebHostControl.ForThisInstance();
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("remote:status", p => Guard("remote:status", p, StatusAsync));
        register("remote:start", p => Guard("remote:start", p, StartAsync));
        register("remote:serve", p => Guard("remote:serve", p, ServeAsync));
        register("remote:pairCode", p => Guard("remote:pairCode", p, PairCodeAsync));
        register("remote:devices", p => Guard("remote:devices", p, DevicesAsync));
        register("remote:revoke", p => Guard("remote:revoke", p, RevokeAsync));
        register("remote:setFullTerminal", p => Guard("remote:setFullTerminal", p, SetFullTerminalAsync));
        register("remote:setApprove", p => Guard("remote:setApprove", p, SetApproveAsync));
        register("remote:setStartAgents", p => Guard("remote:setStartAgents", p, SetStartAgentsAsync));
        register("remote:testPush", p => Guard("remote:testPush", p, TestPushAsync));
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
        var serving = ts.State == "running" && host is not null && await _tailscale.IsServingAsync(host.Port, ct);
        return new Dictionary<string, object?>
        {
            ["tailscale"] = new { state = ts.State, dnsName = ts.DnsName, serving, url = ts.DnsName is null ? null : $"https://{ts.DnsName}:{TailscaleCli.ServePort}/" },
            ["host"] = new { running = host is not null, port = host?.Port, url = host?.Url },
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
        if (ts.State != "running")
        {
            _sender.ReplyError(method, ids, ts.State == "missing" ? "Tailscale is not installed." : "Tailscale is not connected.");
            return;
        }
        if (!await _tailscale.ServeAsync(host.Port, CancellationToken.None))
        {
            _sender.ReplyError(method, ids, "tailscale serve did not succeed. Check that HTTPS is enabled for your tailnet.");
            return;
        }
        _sender.Reply(method, ids, await DescribeAsync(CancellationToken.None));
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
    /// session in a project through its host's backlog) on or off, the same way as Full terminal.
    /// </summary>
    private Task SetStartAgentsAsync(string method, RequestIds ids, JsonElement payload) =>
        SetScopeAsync(method, ids, payload, StartAgentsScope, "start agents");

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
            _store.RevokeWebDevice(id, DateTime.UtcNow);
        DiagnosticLog.Log($"[RemoteAccess] revoked {id}");
        _sender.Reply(method, ids, await DeviceListAsync());
    }
}
