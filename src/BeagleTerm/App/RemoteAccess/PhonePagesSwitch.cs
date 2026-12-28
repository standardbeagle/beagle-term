using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>
/// That the user lets paired phones open this computer's localhost pages, kept beside web.json so that every start of the web host
/// (at log-in, after an update) serves them again. <c>--pages-host</c> on its command line comes first.
/// </summary>
/// <param name="Host">The first of the pages' addresses as the browser sends it, <c>name:port</c>, whether they have that one or not.</param>
/// <param name="Port">The loopback port the web host serves them on.</param>
/// <param name="Shared">The user's click made <c>tailscale serve</c> share that port at <paramref name="Host"/>. Only a share on record may
/// be taken back by the app itself. False when something else uses that address: then the pages are at the others.</param>
/// <param name="Closed">It took it back, and nothing is served until the user turns it on again.</param>
internal sealed record PhonePagesChoice(string Host, int Port, bool Shared = false, bool Closed = false)
{
    public const string FileName = "web.pages.json";

    public static string PathFor(PathSettings settings) =>
        Path.Combine(Path.GetDirectoryName(BeagleTermPaths.WebInfoPathFor(BeagleTermPaths.InstanceName, settings))!, FileName);

    /// <summary>
    /// The record of one of the <see cref="TailscaleCli.MorePagesPorts"/>, beside the choice. It is there from just before that port is
    /// shared until tailscale says that it is not. Each has a file of its own: a version that knows one address writes the choice anew
    /// with only what it knows, and a list in there would be lost, with the shares still made.
    /// <para>
    /// For <see cref="TailscaleCli.PagesPort"/> it is not the choice but what was set aside: our share there was joined by something else,
    /// or made under another name, and may be left alone there later.
    /// </para>
    /// </summary>
    public static string PathFor(string choicePath, int httpsPort) =>
        Path.Combine(Path.GetDirectoryName(choicePath)!, $"web.pages.{httpsPort}.json");

    /// <summary>The names of the other addresses that go with this choice, <c>name:port</c>, shared or not.</summary>
    public IReadOnlyList<string> MoreHosts()
    {
        var first = $":{TailscaleCli.PagesPort}";
        return Host.EndsWith(first, StringComparison.Ordinal) ? [.. TailscaleCli.MorePagesPorts.Select(p => $"{Host[..^first.Length]}:{p}")] : [];
    }

    /// <summary>Whether a phone gets to this address, the first or one of <see cref="MoreHosts"/>: its share is on record, for the port the pages are on.</summary>
    public bool IsShared(string choicePath, string host) =>
        int.TryParse(host.AsSpan(host.LastIndexOf(':') + 1), out var httpsPort)
        && Read(host.Equals(Host, StringComparison.OrdinalIgnoreCase) ? choicePath : PathFor(choicePath, httpsPort)) is { Shared: true } made
        && made.Port == Port && made.Host.Equals(host, StringComparison.OrdinalIgnoreCase);

    /// <summary>The choice, or null when there is none or it cannot be read: then no pages are served.</summary>
    public static PhonePagesChoice? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            return r.ValueKind == JsonValueKind.Object
                && r.TryGetProperty("host", out var h) && h.ValueKind == JsonValueKind.String && h.GetString() is { Length: > 0 } host
                && r.TryGetProperty("port", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var port) && port is > 0 and <= 65535
                ? new PhonePagesChoice(host, port, Is(r, "shared"), Is(r, "closed")) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool Is(JsonElement r, string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>Our own share is there, and what answers behind it is not the web host.</summary>
    /// <param name="servedPort">The port the web host has for its pages; null when it has none.</param>
    public bool IsSharedWithout(int? servedPort) => Shared && servedPort != Port;

    public void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new { host = Host, port = Port, shared = Shared, closed = Closed }));
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>Whether paired phones can open this computer's localhost pages.</summary>
/// <param name="Name"><c>on</c>, <c>off</c>, <c>closed</c> (off, because the web host could not use the port and took our share back), <c>broken</c> (shared, but the web host does not serve them), <c>taken</c> (every one of the ports is
/// used for something that is not ours) or <c>unknown</c> (tailscale did not say).</param>
/// <param name="Serving">The web host serves the pages, whether the port is shared or not.</param>
/// <param name="Port">The loopback port of the pages, there or to come.</param>
/// <param name="Open">The HTTPS ports of the addresses pages have now.</param>
/// <param name="More">Those that turning it on would add. One that is used for something else is in neither.</param>
/// <param name="Lost">Those a page may still be given although something else uses them now. Turning it on leaves them out.</param>
internal sealed record PhonePagesState(string Name, bool Serving, int Port, IReadOnlyList<int> Open, IReadOnlyList<int> More, IReadOnlyList<int> Lost);

/// <summary>
/// Settings → Remote access, "Let paired phones open pages from this computer": the web host serves the pages on a loopback port of
/// its own, and <c>tailscale serve</c> shares that port on <see cref="TailscaleCli.PagesPort"/> and the ones after it. Only the user's click turns it on or off;
/// <see cref="TakeBackAsync"/> is the one thing the web host does by itself.
/// <para>
/// The port is shared only while the web host has it (tests/Statewalk/models/checked/phone-pages-switch.kdl), or whatever else
/// listens there would be on the tailnet: turning on starts the pages first, turning off takes the share back first, and a step that
/// fails is undone. A share of the port that is not ours is never changed.
/// </para>
/// <para>
/// <b>Several addresses:</b> <see cref="TailscaleCli.MorePagesPorts"/> lead to the same loopback port, so the same rule holds for each.
/// They come after the first and go before it. One that something else uses, the first included, costs that address and nothing else.
/// </para>
/// </summary>
internal sealed class PhonePagesSwitch
{
    /// <summary>Overrides the loopback port of the pages (tests); else <see cref="DefaultPort"/>.</summary>
    public const string PortEnvVar = "BEAGLE_WEB_PAGES_PORT";
    public const int DefaultPort = 5291;

    private readonly TailscaleCli _tailscale;
    private readonly Func<WebHostInfo?> _running;
    private readonly Func<CancellationToken, Task<(WebHostInfo? Host, string? Error)>> _restart;
    private readonly string _choicePath;
    private readonly SemaphoreSlim _one = new(1, 1);

    public PhonePagesSwitch(TailscaleCli tailscale, Func<WebHostInfo?> running,
        Func<CancellationToken, Task<(WebHostInfo? Host, string? Error)>> restart, string choicePath)
    {
        (_tailscale, _running, _restart, _choicePath) = (tailscale, running, restart, choicePath);
    }

    private static string AddressOf(string dnsName, int httpsPort = TailscaleCli.PagesPort) => $"{dnsName}:{httpsPort}";

    private int Port(WebHostInfo? host) => host?.PagesPort ?? PhonePagesChoice.Read(_choicePath)?.Port
        ?? (int.TryParse(Environment.GetEnvironmentVariable(PortEnvVar), out var p) && p is > 0 and <= 65535 ? p : DefaultPort);

    private static bool Serves(WebHostInfo? host, string dnsName, int port) =>
        host is { PagesHost: { } name } && host.PagesPort == port && name.Equals(AddressOf(dnsName), StringComparison.OrdinalIgnoreCase);

    public async Task<PhonePagesState> StateAsync(string dnsName, CancellationToken ct)
    {
        var host = _running();
        var port = Port(host);
        var serving = Serves(host, dnsName, port);
        int[] all = [TailscaleCli.PagesPort, .. TailscaleCli.MorePagesPorts];
        var shares = await SharesAsync(all, dnsName, port, ct).ConfigureAwait(false);
        var ours = all.Where((_, i) => shares[i] == TailscaleShare.Ours).ToArray();
        // One made by hand is not used until the click puts it on record. A web host told on its command line uses the first without one.
        bool Recorded(int p) => IsOnRecord(AddressOf(dnsName, p), p, port) || (p == TailscaleCli.PagesPort && !File.Exists(_choicePath));
        var open = ours.Where(Recorded).ToArray();
        var lost = all.Where((p, i) => shares[i] == TailscaleShare.Taken && IsOnRecord(AddressOf(dnsName, p), p, port)).ToArray();
        var name = shares.Contains(TailscaleShare.Unknown) ? "unknown"
            : ours.Length > 0 ? serving && open.Length > 0 ? "on" : "broken"
            : !shares.Contains(TailscaleShare.Free) ? "taken"
            : PhonePagesChoice.Read(_choicePath) is { Closed: true } ? "closed" : "off";
        // A web host that knows one address does not use more, until it is started again.
        var canAdd = name is "off" or "closed" or "broken" || (name == "on" && host!.SeveralPages);
        return new PhonePagesState(name, serving, port, open,
            canAdd ? [.. all.Where((p, i) => shares[i] is TailscaleShare.Free or TailscaleShare.Ours && !open.Contains(p))] : [], name == "on" ? lost : []);
    }

    private Task<TailscaleShare[]> SharesAsync(IReadOnlyList<int> httpsPorts, string dnsName, int port, CancellationToken ct) =>
        _tailscale.SharesAsync([.. httpsPorts.Select(p => (p, (string?)AddressOf(dnsName, p)))], port, ct, toShare: true);

    private bool IsOnRecord(string address, int httpsPort, int port) =>
        PhonePagesChoice.Read(httpsPort == TailscaleCli.PagesPort ? _choicePath : PhonePagesChoice.PathFor(_choicePath, httpsPort)) is { Shared: true } made
        && made.Port == port && made.Host.Equals(address, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Starts the pages, then shares their port at each address that is free. Null when that was done, else what was not. The pages are
    /// on when they have one address; when all are used for something else, nothing is changed.
    /// </summary>
    public async Task<string?> TurnOnAsync(string dnsName, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var problem = await TurnOnFirstAsync(dnsName, ct).ConfigureAwait(false);
            if (problem is not null) return problem;
            problem = await AddMoreAsync(dnsName, ct).ConfigureAwait(false);
            if (problem == Unsaid) return problem;
            // It ended meanwhile. What is shared stays on record, and its next start keeps that or takes it back.
            if (_running() is not { } host || !Serves(host, dnsName, Port(host))) return Ended;
            var state = await StateAsync(dnsName, ct).ConfigureAwait(false);
            if (state.Name is "on" or "unknown") return problem;
            // Not one address was to be had.
            var why = problem is not null ? _notServed : state.Name == "taken" || host.SeveralPages ? Taken : OnlyFirst;
            return why + await EndPagesAsync(ct, Joined(PhonePagesChoice.Read(_choicePath))).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<string?> TurnOnFirstAsync(string dnsName, CancellationToken ct)
    {
        if (_running() is not { } host) return "Start the web host first.";
        var port = Port(host);
        var address = AddressOf(dnsName);
        var before = PhonePagesChoice.Read(_choicePath);
        // One made under another name is still there when tailscale has that name again. It stays on record unless this succeeds.
        var elsewhere = before is { Shared: true } && !before.Host.Equals(address, StringComparison.OrdinalIgnoreCase) ? before : null;
        var share = await LookAsync(_tailscale, address, port, ct, toShare: true).ConfigureAwait(false);
        if (share == TailscaleShare.Unknown) return Unknown;
        if (share == TailscaleShare.Taken)
        {
            var others = await SharesAsync(TailscaleCli.MorePagesPorts, dnsName, port, ct).ConfigureAwait(false);
            if (others.Contains(TailscaleShare.Unknown)) return Unknown;
            if (others.All(s => s == TailscaleShare.Taken)) return Taken;
            SetAside(before);
            (before, elsewhere) = (null, null);
        }

        var served = Serves(host, dnsName, port);
        if (!served)
        {
            new PhonePagesChoice(address, port, Shared: before is { Shared: true } && elsewhere is null && before.Port == port).Write(_choicePath);
            var (started, error) = await _restart(ct).ConfigureAwait(false);
            if (!Serves(started, dnsName, port))
            {
                var why = error ?? $"The web host could not use port {port} on this computer. Another program may have it.";
                // A share from before would now reach whatever has the port.
                if (share == TailscaleShare.Ours) share = await EndOursAsync(_tailscale, address, port, ct).ConfigureAwait(false);
                var gone = share is TailscaleShare.Free or TailscaleShare.Taken;
                if (share == TailscaleShare.Taken) elsewhere ??= Joined(before);
                if (!gone)
                {
                    why += " The port is still shared: press Turn off.";
                    // One made by hand too: the user's click was for it, and on record the web host tries to end it.
                    new PhonePagesChoice(address, port, Shared: true).Write(_choicePath);
                }
                // Those that stay are on record, and the web host tries to end them.
                if (!await EndMoreAsync(ct).ConfigureAwait(false) && gone) why += " Other addresses are still shared: press Turn off.";
                return why + await UndoAsync(started is null, ct, elsewhere, forget: gone).ConfigureAwait(false);
            }
            // The web host that ended may have taken the share back just before (TakeBackAsync).
            share = await LookAsync(_tailscale, address, port, ct, toShare: true).ConfigureAwait(false);
            if (share == TailscaleShare.Taken) SetAside(before);
            if (share == TailscaleShare.Unknown)
            {
                elsewhere?.Write(_choicePath);
                return Unsaid;
            }
        }

        if (share == TailscaleShare.Taken)
        {
            // Left alone, and no page gets this address: the pages are at the others.
            new PhonePagesChoice(address, port).Write(_choicePath);
            return null;
        }
        if (share == TailscaleShare.Ours && IsOnRecord(address, TailscaleCli.PagesPort, port)) return null;
        // On record before it is there: a share nobody knows to be ours would stay for good. One made by hand is made again by this click.
        new PhonePagesChoice(address, port, Shared: true).Write(_choicePath);
        await ServeAsync(TailscaleCli.PagesPort, port, ct).ConfigureAwait(false);
        // What tailscale says now, not the exit code: a command that was cut off may have shared the port.
        share = await LookAsync(_tailscale, address, port, ct).ConfigureAwait(false);
        if (share == TailscaleShare.Ours)
        {
            // What was set aside is this one again.
            if (PhonePagesChoice.Read(AsidePath)?.Host.Equals(address, StringComparison.OrdinalIgnoreCase) == true) File.Delete(AsidePath);
            return null;
        }
        // Not known to be free: the pages and the record stay, so that the port is never shared without them.
        if (share == TailscaleShare.Unknown) return Unsaid;
        if (share == TailscaleShare.Taken)
        {
            // Something else came in between, and ours may be a part of it.
            SetAside(PhonePagesChoice.Read(_choicePath));
            new PhonePagesChoice(address, port).Write(_choicePath);
            return null;
        }
        var now = served ? (await StateAsync(dnsName, ct).ConfigureAwait(false)).Name : null;
        if (now is "on" or "unknown")
        {
            // This press was for one address more.
            SetAside(elsewhere);
            new PhonePagesChoice(address, port).Write(_choicePath);
            return now == "on" ? NotAdded(TailscaleCli.PagesPort) : Unsaid;
        }
        return _notServed + await EndPagesAsync(ct, elsewhere).ConfigureAwait(false);
    }

    /// <summary>Why the last share did not succeed, for when none did. Only used while <see cref="_one"/> is held.</summary>
    private string _notServed = TailscaleCli.NotServed;

    private async Task ServeAsync(int httpsPort, int port, CancellationToken ct) =>
        _notServed = await _tailscale.ServeAsync(httpsPort, port, ct).ConfigureAwait(false) ?? TailscaleCli.NotServed;

    private string AsidePath => PhonePagesChoice.PathFor(_choicePath, TailscaleCli.PagesPort);

    /// <summary>
    /// Something else uses the first address, and the choice is about to say that ours is not there. A share of ours that was on record may
    /// be a part of what is there, or come back with an earlier name: it goes into a record of its own (<see cref="EndRecordedAsync"/>).
    /// </summary>
    private void SetAside(PhonePagesChoice? before)
    {
        if (before is { Shared: true }) (before with { Closed = false }).Write(AsidePath);
    }

    /// <summary>Something else joined our share at the first address: it stays on record, so that ours is ended when it is left alone there.</summary>
    private static PhonePagesChoice? Joined(PhonePagesChoice? before) => before is { Shared: true } ? before with { Closed = true } : null;

    /// <summary>
    /// Shares the other addresses, once the first one is on. The web host takes one on when it is on record, without another start, and
    /// does not use one that is not: so a page never gets an address no phone can reach.
    /// </summary>
    private async Task<string?> AddMoreAsync(string dnsName, CancellationToken ct)
    {
        if (_running() is not { SeveralPages: true, PagesPort: { } port } host || !Serves(host, dnsName, port)) return null;
        foreach (var httpsPort in TailscaleCli.MorePagesPorts)
        {
            // It may have ended meanwhile.
            if (!Serves(_running(), dnsName, port)) return null;
            var (address, path) = (AddressOf(dnsName, httpsPort), PhonePagesChoice.PathFor(_choicePath, httpsPort));
            var share = await LookAsync(_tailscale, address, port, ct, httpsPort, toShare: true).ConfigureAwait(false);
            if (share == TailscaleShare.Unknown) return Unsaid;
            var before = PhonePagesChoice.Read(path);
            // One made under another name is still there when tailscale has that name again.
            var elsewhere = before is not null && !before.Host.Equals(address, StringComparison.OrdinalIgnoreCase) ? before : null;
            if (share == TailscaleShare.Taken)
            {
                // No page gets this address. The record stays: ours may be a part of what is there now, and be left when the rest goes.
                if (elsewhere is null && before is { Shared: true }) (before with { Shared = false }).Write(path);
                continue;
            }
            if (share == TailscaleShare.Ours && IsOnRecord(address, httpsPort, port)) continue;

            new PhonePagesChoice(address, port, Shared: true).Write(path);
            await ServeAsync(httpsPort, port, ct).ConfigureAwait(false);
            share = await LookAsync(_tailscale, address, port, ct, httpsPort).ConfigureAwait(false);
            if (share == TailscaleShare.Ours) continue;
            if (share == TailscaleShare.Unknown) return Unsaid;
            if (share == TailscaleShare.Taken)
            {
                // Something else came in between, and ours may be a part of it.
                new PhonePagesChoice(address, port).Write(path);
                continue;
            }
            if (elsewhere is not null) elsewhere.Write(path);
            else File.Delete(path);
            // The next one would most likely fail the same way, and each can take half a minute.
            return NotAdded(httpsPort);
        }
        return null;
    }

    /// <summary>Ends the shares of the other addresses that are on record. False when one may still be there; it stays on record.</summary>
    private async Task<bool> EndMoreAsync(CancellationToken ct)
    {
        var all = true;
        foreach (var httpsPort in TailscaleCli.MorePagesPorts)
            all &= await EndRecordedAsync(_tailscale, PhonePagesChoice.PathFor(_choicePath, httpsPort), httpsPort, ct).ConfigureAwait(false);
        return all;
    }

    /// <summary>
    /// Ends the share a record of one of the other addresses stands for, then the record. True when nothing is left to do: the share is
    /// gone, or the port is used for something else, and then the record stays (<see cref="AddMoreAsync"/>).
    /// </summary>
    /// <param name="servedPort">A share that leads there is as it should be, and stays.</param>
    private static async Task<bool> EndRecordedAsync(TailscaleCli tailscale, string path, int httpsPort, CancellationToken ct, int? servedPort = null)
    {
        // One that is there and cannot be read now is read again.
        if (PhonePagesChoice.Read(path) is not { } made) return !File.Exists(path);
        if (made.Port == servedPort) return true;
        var share = await EndOursAsync(tailscale, made.Host, made.Port, ct, httpsPort).ConfigureAwait(false);
        if (share == TailscaleShare.Taken)
        {
            if (made.Shared && PhonePagesChoice.Read(path) == made) (made with { Shared = false }).Write(path);
            return true;
        }
        if (share != TailscaleShare.Free) return false;
        // Unless the user turned it on again meanwhile.
        if (PhonePagesChoice.Read(path) == made) File.Delete(path);
        return true;
    }

    /// <summary>The first address was not to be had: ends the others, then the pages, or keeps the pages where another address still leads to them.</summary>
    private async Task<string> EndPagesAsync(CancellationToken ct, PhonePagesChoice? elsewhere)
    {
        if (await EndMoreAsync(ct).ConfigureAwait(false)) return await UndoAsync(restart: true, ct, elsewhere).ConfigureAwait(false);
        // No page gets the first address.
        if (elsewhere is not null) elsewhere.Write(_choicePath);
        else if (PhonePagesChoice.Read(_choicePath) is { Shared: true } made) (made with { Shared = false }).Write(_choicePath);
        return " Other addresses are still shared: press Turn off.";
    }

    /// <summary>Takes the share back, then ends the pages. Null when they are off, else why not.</summary>
    public async Task<string?> TurnOffAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var host = _running();
            var port = Port(host);
            var made = PhonePagesChoice.Read(_choicePath);
            // The first one last: while it is there, Settings shows the pages as on, and Turn off can be pressed again.
            foreach (var httpsPort in TailscaleCli.MorePagesPorts)
            {
                var path = PhonePagesChoice.PathFor(_choicePath, httpsPort);
                var more = PhonePagesChoice.Read(path);
                // Made under another name than the first one: only a tailscale of that name can end it. It stays on record, and the web host tries.
                if (made is not null && more is not null && !made.MoreHosts().Contains(more.Host, StringComparer.OrdinalIgnoreCase)) continue;
                var (still, joined) = await EndByClickAsync(more, httpsPort, port, ct).ConfigureAwait(false);
                if (still is not null) return still;
                if (joined && more is not null) (more with { Shared = false }).Write(path);
                else File.Delete(path);
            }
            // What was set aside goes when it can. It does not keep the pages on.
            await EndRecordedAsync(_tailscale, AsidePath, TailscaleCli.PagesPort, ct).ConfigureAwait(false);
            var (stays, joinedFirst) = await EndByClickAsync(made, TailscaleCli.PagesPort, port, ct).ConfigureAwait(false);
            if (stays is not null) return stays;

            if (joinedFirst && made is { Shared: true }) (made with { Closed = true }).Write(_choicePath);
            else File.Delete(_choicePath);
            if (host?.PagesPort is null) return null;
            var (started, error) = await _restart(ct).ConfigureAwait(false);
            if (started is null) return $"The pages are off, but the web host did not start again: {error}";
            return started.PagesPort is null ? null : "The pages are not shared any more, but the web host still has them until it is stopped and started again.";
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// Ends the share of one address because the user pressed Turn off. <c>Still</c> is null when it is gone, else why not. <c>Joined</c>:
    /// the port is used for something else, and ours may be a part of that, so what is on record stays there.
    /// </summary>
    private async Task<(string? Still, bool Joined)> EndByClickAsync(PhonePagesChoice? made, int httpsPort, int port, CancellationToken ct)
    {
        // With nothing on record there is nothing to lose sight of: whatever tailscale says counts.
        var share = made is { Shared: true } ? await EndOursAsync(_tailscale, made.Host, made.Port, ct, httpsPort).ConfigureAwait(false)
            : await _tailscale.ShareAsync(httpsPort, port, null, ct).ConfigureAwait(false);
        if (share == TailscaleShare.Ours && made is not { Shared: true })
        {
            await _tailscale.StopServingAsync(httpsPort, ct).ConfigureAwait(false);
            share = await _tailscale.ShareAsync(httpsPort, port, null, ct).ConfigureAwait(false);
        }
        return (share switch
        {
            TailscaleShare.Ours => $"Tailscale still shares the pages on port {httpsPort}, so they stay on. Try again.",
            TailscaleShare.Unknown => made is { Shared: true } ? $"Tailscale is not connected as {made.Host}, where the pages were shared, or did not answer. If this computer has another name now, turn the pages on and off once." : Unsaid,
            _ => null,
        }, share == TailscaleShare.Taken);
    }

    /// <summary>
    /// What the pages' port is shared for, asked of the tailscale that is connected as <paramref name="host"/> (<c>name:port</c>).
    /// <para>
    /// One that is not connected, or is signed in as somebody else, knows nothing of our share, and has it again later. So whatever it
    /// says is <c>Unknown</c>, a share there that looks like ours included: that one is somebody's own.
    /// </para>
    /// </summary>
    private static async Task<TailscaleShare> LookAsync(TailscaleCli tailscale, string host, int port, CancellationToken ct, int httpsPort = TailscaleCli.PagesPort, bool toShare = false)
    {
        // Before the share is read: it may connect in between.
        var there = await tailscale.StatusAsync(ct).ConfigureAwait(false) is { State: "running", DnsName: { } name }
            && host.Equals(AddressOf(name, httpsPort), StringComparison.OrdinalIgnoreCase);
        return there ? await tailscale.ShareAsync(httpsPort, port, host, ct, toShare).ConfigureAwait(false) : TailscaleShare.Unknown;
    }

    /// <summary>Ends the share of the pages' port when it leads to <paramref name="port"/>, and says what is there afterwards.</summary>
    private static async Task<TailscaleShare> EndOursAsync(TailscaleCli tailscale, string host, int port, CancellationToken ct, int httpsPort = TailscaleCli.PagesPort)
    {
        var share = await LookAsync(tailscale, host, port, ct, httpsPort).ConfigureAwait(false);
        if (share != TailscaleShare.Ours) return share;
        await tailscale.StopServingAsync(httpsPort, ct).ConfigureAwait(false);
        return await LookAsync(tailscale, host, port, ct, httpsPort).ConfigureAwait(false);
    }

    internal static readonly TimeSpan LookAgain = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The web host started and does not have the port that our share leads to: whatever has it now would be on the tailnet, and be sent
    /// the cookies of this computer's name. So the share goes, and the choice says so until the user turns it on again.
    /// <para>
    /// Only the share the user's click made: on record (<see cref="PhonePagesChoice.Shared"/>), and still exactly that port and target.
    /// Any other stays as it is. While tailscale does not say, nothing is changed and it is asked again: at log-in it may not be up yet.
    /// The other addresses' shares go the same way, each by its own record: also those left by a version that knows only the first.
    /// </para>
    /// </summary>
    /// <param name="servedPort">The port the web host has for its pages; null when it has none. Shares that lead there stay.</param>
    internal static async Task TakeBackAsync(TailscaleCli tailscale, string choicePath, TimeProvider time, CancellationToken ct, int? servedPort = null)
    {
        // Marked closed on the first look only: a choice made later is the click's of a user who turns the pages on now, and this web
        // host is about to end.
        var atStart = PhonePagesChoice.Read(choicePath);
        // One after the other: two commands at once would each write all of tailscale's shares.
        var left = TailscaleCli.MorePagesPorts.Prepend(TailscaleCli.PagesPort).ToList();
        while (true)
        {
            foreach (var httpsPort in left.ToArray())
            {
                try
                {
                    var done = await EndRecordedAsync(tailscale, PhonePagesChoice.PathFor(choicePath, httpsPort), httpsPort, ct, servedPort).ConfigureAwait(false);
                    if (httpsPort == TailscaleCli.PagesPort) done &= await TakeFirstBackAsync(tailscale, choicePath, servedPort, atStart, ct).ConfigureAwait(false);
                    if (done) left.Remove(httpsPort);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    DiagnosticLog.Log($"[RemoteAccess] taking the share of the pages back: {ex.GetType().Name}");
                }
            }
            if (left.Count == 0) return;
            atStart = null;
            await Task.Delay(LookAgain, time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Whether a share on record leads to a port the web host does not have, or may: a record that cannot be read is looked at again.</summary>
    /// <param name="servedPort">The port the web host has for its pages; null when it has none.</param>
    internal static bool MustTakeBack(string choicePath, int? servedPort) =>
        (PhonePagesChoice.Read(choicePath)?.IsSharedWithout(servedPort) ?? Unread(choicePath, servedPort))
        || TailscaleCli.MorePagesPorts.Prepend(TailscaleCli.PagesPort).Select(p => PhonePagesChoice.PathFor(choicePath, p))
            // Shared or not: it is there for as long as a share of ours may be.
            .Any(path => PhonePagesChoice.Read(path) is { } made ? made.Port != servedPort : Unread(path, servedPort));

    private static bool Unread(string path, int? servedPort) => servedPort is null && File.Exists(path);

    /// <summary>True when nothing is left to do for the first address.</summary>
    private static async Task<bool> TakeFirstBackAsync(TailscaleCli tailscale, string choicePath, int? servedPort, PhonePagesChoice? atStart, CancellationToken ct)
    {
        var made = PhonePagesChoice.Read(choicePath);
        // Turned off meanwhile, or not ours. A file that is there and cannot be read now is read again.
        if (made is null) return !File.Exists(choicePath);
        if (!made.IsSharedWithout(servedPort))
        {
            // The pages were at the other addresses, and those go: Settings says why, and the next start does not serve them again.
            if (made is { Shared: false, Closed: false } && made == atStart && servedPort != made.Port) (made with { Closed = true }).Write(choicePath);
            return true;
        }
        var share = await EndOursAsync(tailscale, made.Host, made.Port, ct).ConfigureAwait(false);
        if (share == TailscaleShare.Taken) return true;
        if (share != TailscaleShare.Free) return false;
        DiagnosticLog.Log($"[RemoteAccess] the web host does not have 127.0.0.1:{made.Port}: the pages are not shared any more");
        // Unless the user turned it off, or on again, meanwhile.
        if (PhonePagesChoice.Read(choicePath) == made) (made with { Shared = false, Closed = true }).Write(choicePath);
        return true;
    }

    private const string Unsaid = "Tailscale did not say whether it shares the pages. Press Check again.";
    private const string Unknown = "Tailscale did not say what it shares, so nothing was changed.";
    private const string Ended = "The web host ended while the pages were turned on. Start it again, then look here whether they are on.";
    private static readonly string OnlyFirst = $"This web host uses only port {TailscaleCli.PagesPort} for pages, and something else uses that port of your tailnet address.";
    private static string NotAdded(int httpsPort) => $"The pages are on, but tailscale serve did not succeed for port {httpsPort}. Try again for more addresses.";
    private static readonly string Taken = $"Ports {TailscaleCli.PagesPort} to {TailscaleCli.MorePagesPorts[^1]} of your tailnet address are all used for something else, so none of them was changed.";

    /// <summary>The web host as it was before, and what to add to the answer when it did not come back.</summary>
    /// <param name="forget">Nothing of ours is shared. Else the record stays, and with it the web host's own tries to end the share.</param>
    /// <param name="elsewhere">A share on record under another name, which goes back on record.</param>
    private async Task<string> UndoAsync(bool restart, CancellationToken ct, PhonePagesChoice? elsewhere, bool forget = true)
    {
        if (forget && elsewhere is not null) elsewhere.Write(_choicePath);
        else if (forget) File.Delete(_choicePath);
        if (!restart) return "";
        var (host, _) = await _restart(ct).ConfigureAwait(false);
        return host is null ? " The web host is not running now: press Start the web host." : "";
    }
}
