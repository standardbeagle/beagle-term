using System.Net.WebSockets;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.Store;

namespace BeagleTerm.Web.Auth;

/// <summary>
/// The web host's device state, in one place: the device table (the record), pairing, sessions, the device
/// sockets, and the one revocation path. Built by <see cref="WebHost.RunAsync"/> over the router's store and the
/// local daemon, and by tests over a temp store and a fake approver.
/// </summary>
internal sealed class WebAuth : IDisposable
{
    /// <summary>How often <see cref="Sweep"/> runs.</summary>
    public static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time;

    public WebAuth(SessionStore store, IDeviceApprover approver, TimeProvider? time = null, DeviceSocketHub? hub = null)
    {
        _time = time ?? TimeProvider.System;
        Store = store;
        Pairing = new Pairing(store, approver, _time);
        Sessions = new DeviceSessions(store, _time);
        Approvals = new WebApprovals(store, _time) { Grant = GrantScope };
        Hub = hub ?? new DeviceSocketHub(_time);
    }

    public SessionStore Store { get; }
    public Pairing Pairing { get; }
    public DeviceSessions Sessions { get; }
    /// <summary>Consent approvals with WebAuthn user verification (registration, challenges, the relay).</summary>
    public WebApprovals Approvals { get; }
    public DeviceSocketHub Hub { get; }
    public TimeProvider Time => _time;

    /// <summary>Web Push, when the host has its keys (W6): <c>push.test</c> on web.sock sends through it.</summary>
    public Push.WebPushService? Push { get; set; }

    /// <summary>The files the paired devices are saving, when this host can read files; what ends a device's access ends them.</summary>
    internal WebDownloads? Downloads { get; set; }

    /// <summary>The files the paired devices are looking at, likewise.</summary>
    internal WebViews? Views { get; set; }

    /// <summary>Every file on its way to a device that may no longer have any.</summary>
    internal void CutFiles(string deviceId)
    {
        Downloads?.Cut(deviceId);
        Views?.Cut(deviceId);
    }

    /// <summary>The dev server pages the paired devices have open, when this host relays them.</summary>
    internal WebPages? Pages { get; set; }

    /// <summary>
    /// Revokes a device: the row is marked, its sessions and nonces are dropped, its sockets are closed with
    /// 4403. True when the row was active. The desktop window reaches this through web.sock; when no web host
    /// runs it writes the row itself, and a host started later never lets that device in.
    /// </summary>
    public (bool Revoked, int Cut) Revoke(string deviceId)
    {
        var revoked = Store.RevokeWebDevice(deviceId, _time.GetUtcNow().UtcDateTime);
        Sessions.Forget(deviceId);
        Approvals.Forget(deviceId);
        CutFiles(deviceId);
        Pages?.Cut(deviceId);
        var cut = Hub.Cut(deviceId, DeviceSocketHub.ClosedRevoked, "revoked");
        // It reads the table, so it comes after everything that ends the access.
        Pages?.Forget();
        _ = CancelGivenAsync();
        if (revoked) DiagnosticLog.Log($"[WebAuth] revoked {deviceId}");
        return (revoked, cut);
    }

    /// <summary>
    /// The periodic sweep: expired codes, nonces and sessions; devices idle past 90 days expired; revoked rows
    /// past retention deleted; and every device with a session or a socket re-read from the table, so a
    /// revocation written while web.sock was unreachable still cuts the device within one sweep.
    /// </summary>
    public void Sweep()
    {
        Pairing.Sweep();
        Sessions.Sweep();
        Approvals.Sweep();
        Downloads?.Sweep();
        Views?.Sweep();
        try
        {
            var (expired, deleted) = Store.PruneWebDevices(_time.GetUtcNow().UtcDateTime);
            if (expired.Count > 0 || deleted > 0)
                DiagnosticLog.Log($"[WebAuth] sweep: {expired.Count} device(s) expired, {deleted} old row(s) deleted");
            var live = Sessions.DevicesWithSessions().Concat(Hub.Connected.Keys)
                .Concat(Downloads?.Devices() ?? []).Concat(Views?.Devices() ?? []).Distinct(StringComparer.Ordinal);
            foreach (var id in live)
                if (Store.GetWebDevice(id) is not { IsActive: true } device)
                {
                    Sessions.Forget(id);
                    Approvals.Forget(id);
                    CutFiles(id);
                    Hub.Cut(id, DeviceSocketHub.ClosedRevoked, "revoked");
                }
                // A scope change written while web.sock was unreachable reaches the open sockets and downloads here.
                else
                {
                    if (!device.Scopes.Contains(DeviceGate.Files)) CutFiles(id);
                    Hub.Rescope(id, DeviceGate.Known(device.Scopes));
                }
            Pages?.Sweep();
            Pages?.Forget();
            _ = CancelGivenAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebAuth] sweep failed: {ex.GetType().Name}");
        }
    }

    /// <summary>Takes back what a removed device gave for hosts that are away, on this computer's daemon; false: not yet.</summary>
    public Func<string, Task<bool>>? CancelGiven { get; set; }

    private readonly HashSet<string> _cancelled = new(StringComparer.Ordinal);
    private int _cancelling;

    /// <summary>
    /// Asks it for every device that is removed, also one removed while no web host ran, until the daemon has taken it: at once, then with each <see cref="Sweep"/>.
    /// </summary>
    internal async Task CancelGivenAsync()
    {
        if (CancelGiven is not { } cancel || Interlocked.Exchange(ref _cancelling, 1) == 1) return;
        try
        {
            foreach (var device in Store.ListWebDevices().Where(d => !d.IsActive && !_cancelled.Contains(d.Id)))
                if (await cancel(device.Id).ConfigureAwait(false)) _cancelled.Add(device.Id);
                else break;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebAuth] what removed devices gave was not taken back yet: {ex.GetType().Name}");
        }
        finally { Volatile.Write(ref _cancelling, 0); }
    }

    /// <summary>
    /// A device's scopes changed in the table (Settings → Remote access, "Full terminal"): its open sockets take
    /// the new scopes at once, without a reconnect. True when the device is active.
    /// </summary>
    public bool Rescope(string deviceId)
    {
        if (Store.GetWebDevice(deviceId) is not { IsActive: true } device) return false;
        if (!device.Scopes.Contains(DeviceGate.Files)) CutFiles(deviceId);
        if (!device.Scopes.Contains(DeviceGate.Terminal)) Pages?.Cut(deviceId);
        var n = Hub.Rescope(deviceId, DeviceGate.Known(device.Scopes));
        DiagnosticLog.Log($"[WebAuth] rescoped {deviceId} ({n} socket(s))");
        return true;
    }

    /// <summary>
    /// The scopes a window may turn on or off for a device here from another computer (<c>webhost.call
    /// device.setScope</c>): Settings' three checkboxes. Observe and respond are every paired device's.
    /// </summary>
    internal static readonly string[] SettableScopes = [DeviceGate.Terminal, DeviceGate.Agents, DeviceGate.Files, DeviceGate.Chats, DeviceGate.Approve];

    /// <summary>
    /// Turns one of <see cref="SettableScopes"/> on or off for an active device and gives its open sockets the new
    /// scopes at once — what Settings does for this computer's devices by writing the row and asking
    /// <c>device.rescope</c>. Only the window's relayed call reaches it (<see cref="HandleWindowCallAsync"/>): not web.sock, not a device.
    /// </summary>
    public bool SetScope(string deviceId, string scope, bool enabled)
    {
        if (!SettableScopes.Contains(scope, StringComparer.Ordinal)) return false;
        if (Store.GetWebDevice(deviceId) is not { IsActive: true } device) return false;
        var scopes = device.Scopes.Where(s => s != scope).ToList();
        if (enabled) scopes.Add(scope);
        if (!Store.SetWebDeviceScopes(deviceId, scopes)) return false;
        DiagnosticLog.Log($"[WebAuth] {scope} {(enabled ? "on" : "off")} for {deviceId}");
        return Rescope(deviceId);
    }

    /// <summary>
    /// Turns a scope on for a device that asked for it itself, with the user verified (<see cref="WebApprovals.ScopeGrant"/>).
    /// Whether it may (<c>approve</c>) is decided in the same write, so this never undoes a change made at the computer.
    /// </summary>
    private bool GrantScope(string deviceId, string scope) =>
        Store.AddWebDeviceScope(deviceId, scope, ifItHas: DeviceGate.Approve) && Rescope(deviceId);

    /// <summary>
    /// One request the user's window relays from another computer through this computer's session server
    /// (<c>webhost.call</c>, which only a local window there may send): web.sock's requests, plus
    /// <c>device.setScope</c>. That one is not on web.sock: any process of the user's reaches web.sock, and widening a
    /// device's scopes is the window's to do, exactly as it is for this computer's devices.
    /// </summary>
    public Task<object> HandleWindowCallAsync(JsonElement request)
    {
        var method = request.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        if (method != "device.setScope") return HandleControlAsync(request);
        object reply = request.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            && DeviceSessions.IsDeviceId(id.GetString())
            && request.TryGetProperty("scope", out var sc) && sc.ValueKind == JsonValueKind.String
            && request.TryGetProperty("enabled", out var en) && en.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? SetScope(id.GetString()!, sc.GetString()!, en.ValueKind == JsonValueKind.True)
                    ? new { devices = ListDevices() } : new { error = "no-device" }
                : new { error = "bad-request" };
        return Task.FromResult(reply);
    }

    /// <summary>One web.sock request (<see cref="WebControlSocket"/>).</summary>
    public async Task<object> HandleControlAsync(JsonElement request)
    {
        var method = request.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        if (method == "push.test")
            return await TestPushAsync(request).ConfigureAwait(false);
        object reply = method switch
        {
            "code.create" => Pairing.CreateCode() is { } c
                ? new { code = c.Code, expiresAt = c.ExpiresAt.ToString("o") }
                : new { error = "too-many-codes" },
            "devices.connected" => new { connected = Hub.Connected },
            "devices.list" => new { devices = ListDevices() },
            "device.rescope" when request.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.String
                && DeviceSessions.IsDeviceId(rid.GetString()) => new { rescoped = Rescope(rid.GetString()!) },
            "device.revoke" when request.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && DeviceSessions.IsDeviceId(id.GetString()) => Revoke(id.GetString()!) is var r
                    ? new { revoked = r.Revoked, cut = r.Cut } : null!,
            _ => new { error = "bad-request" },
        };
        return reply;
    }

    /// <summary>
    /// The active devices as Settings lists them, for a window on another computer (<c>webhost.call devices.list</c>
    /// through this computer's session server): no key, no push endpoint, no credential.
    /// </summary>
    private object[] ListDevices()
    {
        var connected = Hub.Connected;
        return Store.ListWebDevices().Where(d => d.IsActive).Take(64).Select(d => (object)new
        {
            id = d.Id,
            label = d.Label,
            fingerprint = d.Fingerprint,
            scopes = d.Scopes,
            createdAt = d.CreatedAt.ToString("o"),
            lastSeenAt = d.LastSeenAt.ToString("o"),
            connected = connected.GetValueOrDefault(d.Id),
        }).ToArray();
    }

    /// <summary>
    /// <c>{"method":"push.test","id":"d_…"}</c>: Settings' "Send a test push", now, to that device. Answers
    /// <c>{sent: true, status}</c>, or <c>{error}</c>: <c>no-push</c> (this host has no push keys),
    /// <c>not-subscribed</c>, <c>gone</c> (the push service dropped the subscription; it was removed) or
    /// <c>failed</c> (with the push service's status when it answered).
    /// </summary>
    private async Task<object> TestPushAsync(JsonElement request)
    {
        if (!(request.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && DeviceSessions.IsDeviceId(id.GetString())))
            return new { error = "bad-request" };
        if (Push is null) return new { error = "no-push" };
        var (outcome, status) = await Push.Notifier.SendTestAsync(id.GetString()!, CancellationToken.None).ConfigureAwait(false);
        return outcome switch
        {
            null => new { error = "not-subscribed" },
            Web.Push.PushOutcome.Delivered => new { sent = true, status },
            Web.Push.PushOutcome.Gone => new { error = "gone", status },
            _ => (object)new { error = "failed", status },
        };
    }

    public void Dispose() => Hub.Dispose();
}

/// <summary>The local session server asks the user (<c>webdevice.ask</c>), as the remote window this host is.</summary>
internal sealed class DaemonDeviceApprover(Func<CancellationToken, Task<BeagleTerm.Pty.Transport.ISessionBridge>> bridge) : IDeviceApprover
{
    public async Task<DeviceApproval> AskAsync(string label, string fingerprint, CancellationToken ct)
    {
        var b = await bridge(ct).ConfigureAwait(false);
        var response = await b.SendRequestAsync("webdevice.ask",
            WindowDeclaration.Remote.Into(new Dictionary<string, object?> { ["label"] = label, ["fingerprint"] = fingerprint }), ct)
            .ConfigureAwait(false);
        if (response.Error is not null || response.Result is not { ValueKind: JsonValueKind.Object } r) return "unavailable";
        var outcome = r.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() ?? "unavailable" : "unavailable";
        return new DeviceApproval(outcome, r.TryGetProperty("fullTerminal", out var f) && f.ValueKind == JsonValueKind.True,
            r.TryGetProperty("approve", out var a) && a.ValueKind == JsonValueKind.True);
    }
}
