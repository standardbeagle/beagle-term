using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>
/// That the user lets paired phones open this computer's localhost pages, kept beside web.json so that every start of the web host
/// (at log-in, after an update) serves them again. <c>--pages-host</c> on its command line comes first.
/// </summary>
/// <param name="Host">The pages' address as the browser sends it, <c>name:port</c>.</param>
/// <param name="Port">The loopback port the web host serves them on.</param>
/// <param name="Shared">The user's click made <c>tailscale serve</c> share that port. The only share the app may take back by itself.</param>
/// <param name="Closed">It took it back, and nothing is served until the user turns it on again.</param>
internal sealed record PhonePagesChoice(string Host, int Port, bool Shared = false, bool Closed = false)
{
    public const string FileName = "web.pages.json";

    public static string PathFor(PathSettings settings) =>
        Path.Combine(Path.GetDirectoryName(BeagleTermPaths.WebInfoPathFor(BeagleTermPaths.InstanceName, settings))!, FileName);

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
/// <param name="Name"><c>on</c>, <c>off</c>, <c>closed</c> (off, because the web host could not use the port and took our share back), <c>broken</c> (shared, but the web host does not serve them), <c>taken</c> (the port is
/// shared for something that is not ours) or <c>unknown</c> (tailscale did not say).</param>
/// <param name="Serving">The web host serves the pages, whether the port is shared or not.</param>
/// <param name="Port">The loopback port of the pages, there or to come.</param>
internal sealed record PhonePagesState(string Name, bool Serving, int Port);

/// <summary>
/// Settings → Remote access, "Let paired phones open pages from this computer": the web host serves the pages on a loopback port of
/// its own, and <c>tailscale serve</c> shares that port on <see cref="TailscaleCli.PagesPort"/>. Only the user's click turns it on or off;
/// <see cref="TakeBackAsync"/> is the one thing the web host does by itself.
/// <para>
/// The port is shared only while the web host has it (tests/Statewalk/models/checked/phone-pages-switch.kdl), or whatever else
/// listens there would be on the tailnet: turning on starts the pages first, turning off takes the share back first, and a step that
/// fails is undone. A share of the port that is not ours is never changed.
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

    private static string AddressOf(string dnsName) => $"{dnsName}:{TailscaleCli.PagesPort}";

    private int Port(WebHostInfo? host) => host?.PagesPort ?? PhonePagesChoice.Read(_choicePath)?.Port
        ?? (int.TryParse(Environment.GetEnvironmentVariable(PortEnvVar), out var p) && p is > 0 and <= 65535 ? p : DefaultPort);

    private static bool Serves(WebHostInfo? host, string dnsName, int port) =>
        host is { PagesHost: { } name } && host.PagesPort == port && name.Equals(AddressOf(dnsName), StringComparison.OrdinalIgnoreCase);

    public async Task<PhonePagesState> StateAsync(string dnsName, CancellationToken ct)
    {
        var host = _running();
        var port = Port(host);
        var serving = Serves(host, dnsName, port);
        return new PhonePagesState(await _tailscale.ShareAsync(TailscaleCli.PagesPort, port, AddressOf(dnsName), ct).ConfigureAwait(false) switch
        {
            TailscaleShare.Ours => serving ? "on" : "broken",
            TailscaleShare.Free => PhonePagesChoice.Read(_choicePath) is { Closed: true } ? "closed" : "off",
            TailscaleShare.Taken => "taken",
            _ => "unknown",
        }, serving, port);
    }

    /// <summary>Starts the pages, then shares their port. Null when they are on, else why not; then nothing is shared that was not before.</summary>
    public async Task<string?> TurnOnAsync(string dnsName, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_running() is not { } host) return "Start the web host first.";
            var port = Port(host);
            var address = AddressOf(dnsName);
            var before = PhonePagesChoice.Read(_choicePath);
            // One made under another name is still there when tailscale has that name again. It stays on record unless this succeeds.
            var elsewhere = before is { Shared: true } && !before.Host.Equals(address, StringComparison.OrdinalIgnoreCase) ? before : null;
            var share = await LookAsync(_tailscale, address, port, ct).ConfigureAwait(false);
            if (share == TailscaleShare.Taken) return Taken;
            if (share == TailscaleShare.Unknown) return Unknown;

            if (!Serves(host, dnsName, port))
            {
                new PhonePagesChoice(address, port, Shared: before is { Shared: true } && elsewhere is null && before.Port == port).Write(_choicePath);
                var (started, error) = await _restart(ct).ConfigureAwait(false);
                if (!Serves(started, dnsName, port))
                {
                    var why = error ?? $"The web host could not use port {port} on this computer. Another program may have it.";
                    // A share from before would now reach whatever has the port.
                    var gone = share != TailscaleShare.Ours
                        || await EndOursAsync(_tailscale, address, port, ct).ConfigureAwait(false) is TailscaleShare.Free or TailscaleShare.Taken;
                    if (!gone)
                    {
                        why += " The port is still shared: press Turn off.";
                        // One made by hand too: the user's click was for it, and on record the web host tries to end it.
                        new PhonePagesChoice(address, port, Shared: true).Write(_choicePath);
                    }
                    return why + await UndoAsync(started is null, ct, elsewhere, forget: gone).ConfigureAwait(false);
                }
                // The web host that ended may have taken the share back just before (TakeBackAsync).
                share = await LookAsync(_tailscale, address, port, ct).ConfigureAwait(false);
                if (share == TailscaleShare.Taken) return Taken + await UndoAsync(restart: true, ct, elsewhere).ConfigureAwait(false);
                if (share == TailscaleShare.Unknown)
                {
                    elsewhere?.Write(_choicePath);
                    return Unsaid;
                }
            }

            if (share == TailscaleShare.Ours && PhonePagesChoice.Read(_choicePath) is { Shared: true }) return null;
            // On record before it is there: a share nobody knows to be ours would stay for good. One made by hand is made again by this click.
            new PhonePagesChoice(address, port, Shared: true).Write(_choicePath);
            await _tailscale.ServeAsync(TailscaleCli.PagesPort, port, ct).ConfigureAwait(false);
            // What tailscale says now, not the exit code: a command that was cut off may have shared the port.
            share = await LookAsync(_tailscale, address, port, ct).ConfigureAwait(false);
            if (share == TailscaleShare.Ours) return null;
            // Not known to be free: the pages and the record stay, so that the port is never shared without them.
            if (share == TailscaleShare.Unknown) return Unsaid;
            return "tailscale serve did not succeed. Check that HTTPS is enabled for your tailnet." + await UndoAsync(restart: true, ct, elsewhere).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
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
            // With nothing on record there is nothing to lose sight of: whatever tailscale says counts.
            var share = made is { Shared: true } ? await EndOursAsync(_tailscale, made.Host, port, ct).ConfigureAwait(false)
                : await _tailscale.ShareAsync(TailscaleCli.PagesPort, port, null, ct).ConfigureAwait(false);
            if (share == TailscaleShare.Ours && made is not { Shared: true })
            {
                await _tailscale.StopServingAsync(TailscaleCli.PagesPort, ct).ConfigureAwait(false);
                share = await _tailscale.ShareAsync(TailscaleCli.PagesPort, port, null, ct).ConfigureAwait(false);
            }
            if (share == TailscaleShare.Ours) return "Tailscale still shares the pages, so nothing was changed. Try again.";
            if (share == TailscaleShare.Unknown)
                return made is { Shared: true } ? $"Tailscale is not connected as {made.Host}, where the pages were shared, or did not answer. If this computer has another name now, turn the pages on and off once." : Unknown;

            File.Delete(_choicePath);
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
    /// What the pages' port is shared for, asked of the tailscale that is connected as <paramref name="host"/> (<c>name:port</c>).
    /// <para>
    /// One that is not connected, or is signed in as somebody else, knows nothing of our share, and has it again later. So whatever it
    /// says is <c>Unknown</c>, a share there that looks like ours included: that one is somebody's own.
    /// </para>
    /// </summary>
    private static async Task<TailscaleShare> LookAsync(TailscaleCli tailscale, string host, int port, CancellationToken ct)
    {
        // Before the share is read: it may connect in between.
        var there = await tailscale.StatusAsync(ct).ConfigureAwait(false) is { State: "running", DnsName: { } name }
            && host.Equals(AddressOf(name), StringComparison.OrdinalIgnoreCase);
        return there ? await tailscale.ShareAsync(TailscaleCli.PagesPort, port, host, ct).ConfigureAwait(false) : TailscaleShare.Unknown;
    }

    /// <summary>Ends the share of the pages' port when it leads to <paramref name="port"/>, and says what is there afterwards.</summary>
    private static async Task<TailscaleShare> EndOursAsync(TailscaleCli tailscale, string host, int port, CancellationToken ct)
    {
        var share = await LookAsync(tailscale, host, port, ct).ConfigureAwait(false);
        if (share != TailscaleShare.Ours) return share;
        await tailscale.StopServingAsync(TailscaleCli.PagesPort, ct).ConfigureAwait(false);
        return await LookAsync(tailscale, host, port, ct).ConfigureAwait(false);
    }

    internal static readonly TimeSpan LookAgain = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The web host started and does not have the port that our share leads to: whatever has it now would be on the tailnet, and be sent
    /// the cookies of this computer's name. So the share goes, and the choice says so until the user turns it on again.
    /// <para>
    /// Only the share the user's click made: on record (<see cref="PhonePagesChoice.Shared"/>), and still exactly that port and target.
    /// Any other stays as it is. While tailscale does not say, nothing is changed and it is asked again: at log-in it may not be up yet.
    /// </para>
    /// </summary>
    internal static async Task TakeBackAsync(TailscaleCli tailscale, string choicePath, TimeProvider time, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                var made = PhonePagesChoice.Read(choicePath);
                // Turned off meanwhile, or not ours. A file that is there and cannot be read now is read again.
                if (made is { Shared: false } || (made is null && !File.Exists(choicePath))) return;
                if (made is not null)
                {
                    var share = await EndOursAsync(tailscale, made.Host, made.Port, ct).ConfigureAwait(false);
                    if (share == TailscaleShare.Taken) return;
                    if (share == TailscaleShare.Free)
                    {
                        DiagnosticLog.Log($"[RemoteAccess] the web host does not have 127.0.0.1:{made.Port}: the pages are not shared any more");
                        // Unless the user turned it off, or on again, meanwhile.
                        if (PhonePagesChoice.Read(choicePath) == made) (made with { Shared = false, Closed = true }).Write(choicePath);
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                DiagnosticLog.Log($"[RemoteAccess] taking the share of the pages back: {ex.GetType().Name}");
            }
            await Task.Delay(LookAgain, time, ct).ConfigureAwait(false);
        }
    }

    private const string Unsaid = "Tailscale did not say whether it shares the pages. Press Check again.";
    private const string Unknown = "Tailscale did not say what it shares, so nothing was changed.";
    private static readonly string Taken = $"Port {TailscaleCli.PagesPort} of your tailnet address is already used for something else, so nothing was changed.";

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
