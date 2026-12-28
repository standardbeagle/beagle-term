using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>What <c>tailscale status --json</c> says about this machine.</summary>
/// <param name="State"><c>missing</c> (no tailscale), <c>stopped</c> (installed, not connected) or <c>running</c>.</param>
/// <param name="DnsName">This machine's MagicDNS name (<c>box.tailnet.ts.net</c>, no trailing dot), when running.</param>
internal sealed record TailscaleState(string State, string? DnsName);

/// <summary>What <c>tailscale serve</c> does with one HTTPS port of this machine.</summary>
internal enum TailscaleShare
{
    /// <summary>It could not be read.</summary>
    Unknown,
    /// <summary>Nothing.</summary>
    Free,
    /// <summary>It forwards to the asked loopback port, on the tailnet only, and does nothing else.</summary>
    Ours,
    /// <summary>Anything else, on the internet too (Funnel).</summary>
    Taken,
}

/// <summary>Runs one command; null when the executable could not be started at all. One that failed without an answer gives its complaint instead.</summary>
internal delegate Task<(int ExitCode, string Stdout)?> CommandRunner(string fileName, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct);

/// <summary>
/// The tailscale CLI, for Settings → Remote access (DESIGN.md: "Settings detects <c>tailscale status --json</c>
/// and runs serve only when the user clicks"). Detection only reads. <see cref="ServeAsync"/> and
/// <see cref="StopServingAsync"/> are the calls that change anything, and only the user's click reaches them, with one exception that only
/// closes: <see cref="PhonePagesSwitch.TakeBackAsync"/>. <c>BEAGLE_TAILSCALE</c> names the executable
/// (the E2E suite points it at a fake that records its arguments; no test ever runs the real one).
/// </summary>
internal sealed class TailscaleCli
{
    public const string ExecutableEnvVar = "BEAGLE_TAILSCALE";
    public const int ServePort = 8443;

    /// <summary>The first HTTPS port of dev servers' pages (<see cref="PhonePagesSwitch"/>).</summary>
    public const int PagesPort = 8444;

    /// <summary>Three more, so that several pages can be open, each at an address of its own.</summary>
    public static readonly IReadOnlyList<int> MorePagesPorts = [8445, 8446, 8447];

    private readonly CommandRunner _run;
    private readonly Func<IEnumerable<IPEndPoint>> _listeners;
    private readonly string _executable;

    /// <param name="listeners">What listens on this computer; none with a <paramref name="run"/> of a test's own that does not say.</param>
    public TailscaleCli(CommandRunner? run = null, string? executable = null, Func<IEnumerable<IPEndPoint>>? listeners = null)
    {
        _listeners = listeners ?? (run is null ? () => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners() : () => []);
        _run = run ?? RunProcessAsync;
        _executable = executable ?? (Environment.GetEnvironmentVariable(ExecutableEnvVar) is { Length: > 0 } env ? env : DefaultExecutable());
    }

    public string Executable => _executable;

    private static string DefaultExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
            return File.Exists(installed) ? installed : "tailscale.exe";
        }
        if (OperatingSystem.IsMacOS() && File.Exists("/Applications/Tailscale.app/Contents/MacOS/Tailscale"))
            return "/Applications/Tailscale.app/Contents/MacOS/Tailscale";
        return "tailscale";
    }

    public async Task<TailscaleState> StatusAsync(CancellationToken ct)
    {
        var result = await _run(_executable, ["status", "--json"], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (result is not { } r) return new TailscaleState("missing", null);
        return Parse(r.ExitCode, r.Stdout);
    }

    /// <summary>Reads <c>status --json</c>: <c>BackendState == "Running"</c> and <c>Self.DNSName</c>.</summary>
    internal static TailscaleState Parse(int exitCode, string stdout)
    {
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            var state = root.TryGetProperty("BackendState", out var bs) && bs.ValueKind == JsonValueKind.String ? bs.GetString() : null;
            var dns = root.TryGetProperty("Self", out var self) && self.ValueKind == JsonValueKind.Object
                && self.TryGetProperty("DNSName", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()?.TrimEnd('.') : null;
            if (state == "Running" && !string.IsNullOrEmpty(dns) && IsDnsName(dns))
                return new TailscaleState("running", dns.ToLowerInvariant());
            return new TailscaleState("stopped", null);
        }
        catch (JsonException)
        {
            return new TailscaleState("stopped", null);
        }
    }

    /// <summary>Whether <c>tailscale serve</c> already forwards :8443 to <paramref name="port"/> on loopback.</summary>
    public async Task<bool> IsServingAsync(int port, CancellationToken ct)
    {
        var result = await _run(_executable, ["serve", "status", "--json"], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        return result is { ExitCode: 0 } r && r.Stdout.Contains($"127.0.0.1:{port}", StringComparison.Ordinal)
            && r.Stdout.Contains(ServePort.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Publishes the loopback web host on the tailnet at <see cref="ServePort"/>, with a real certificate. Only ever called from the
    /// user's click. Null when it is there, else what to tell the user. <c>tailscale serve</c> replaces what the port was used for
    /// without asking, so a port that is used for anything else is refused first.
    /// </summary>
    /// <param name="dnsName">This machine's name, from <see cref="StatusAsync"/>.</param>
    public async Task<string?> PublishAsync(string dnsName, int port, CancellationToken ct)
    {
        var said = await ServeStatusAsync(ct).ConfigureAwait(false);
        switch (said is null ? TailscaleShare.Unknown : ParseShare(said, ServePort, port, $"{dnsName}:{ServePort}"))
        {
            case TailscaleShare.Ours: return null;
            case TailscaleShare.Taken:
                return $"Port {ServePort} of your tailnet address is already used for something else, so nothing was changed. \"tailscale serve status\" shows what it is.";
            case TailscaleShare.Unknown: return "Tailscale did not say what it shares, so nothing was changed. Try again.";
        }
        if (IsListenedOnByAnother(said!, ServePort))
            return $"Another program on this computer already uses port {ServePort} of your tailnet address, so nothing was changed.";
        return await ServeAsync(ServePort, port, ct).ConfigureAwait(false);
    }

    /// <summary>What to tell the user when <c>tailscale serve</c> failed and did not say why.</summary>
    public const string NotServed = "tailscale serve did not succeed. Check that HTTPS is enabled for your tailnet.";

    /// <summary>On Linux only root may share something, until root names a user who may too.</summary>
    internal static readonly string NotAllowed = "Tailscale does not let your user account share anything on the tailnet, so nothing was shared."
        + (OperatingSystem.IsLinux() ? " Run this once in a terminal, then try again: sudo tailscale set --operator=$USER" : "");

    private async Task<string?> ServeStatusAsync(CancellationToken ct) =>
        await _run(_executable, ["serve", "status", "--json"], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false) is { ExitCode: 0 } r ? r.Stdout : null;

    /// <summary>
    /// Whether a program has this port of the tailnet address for itself. <c>tailscale serve status</c> does not know of it, and a share
    /// of the port would lead phones to that program. Tailscale listens there itself for a share it has, under an earlier name of this
    /// computer too, so then nothing can be said.
    /// </summary>
    /// <param name="said">What <c>serve status --json</c> answered.</param>
    private bool IsListenedOnByAnother(string said, int port)
    {
        if (ParseShare(said, port, port) != TailscaleShare.Free) return false;
        try { return _listeners().Any(l => l.Port == port && IsTailnetAddress(l.Address)); }
        catch (NetworkInformationException) { return false; }
    }

    /// <summary>100.64.0.0/10 or fd7a:115c:a1e0::/48, the addresses Tailscale gives.</summary>
    private static bool IsTailnetAddress(IPAddress address)
    {
        var b = (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).GetAddressBytes();
        return b.Length == 4 ? b[0] == 100 && (b[1] & 0xC0) == 64 : b.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0]);
    }

    /// <summary>
    /// <c>tailscale serve --bg --https=&lt;httpsPort&gt; http://127.0.0.1:&lt;port&gt;</c>. It replaces what the port was used for: the
    /// caller makes sure that it is free. Null when it succeeded, else what to tell the user.
    /// </summary>
    public async Task<string?> ServeAsync(int httpsPort, int port, CancellationToken ct)
    {
        if (port is <= 0 or > 65535) return NotServed;
        var result = await _run(_executable, ["serve", "--bg", $"--https={httpsPort}", $"http://127.0.0.1:{port}"],
            TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        DiagnosticLog.Log($"[RemoteAccess] tailscale serve {httpsPort} for 127.0.0.1:{port}: {(result is { } r ? "exit " + r.ExitCode : "not started")}");
        if (result is { ExitCode: 0 }) return null;
        return result is { } failed && failed.Stdout.Contains("access denied", StringComparison.OrdinalIgnoreCase) ? NotAllowed : NotServed;
    }

    /// <summary><c>tailscale serve --https=&lt;port&gt; off</c>. The caller makes sure that the share is ours.</summary>
    public async Task StopServingAsync(int httpsPort, CancellationToken ct)
    {
        var result = await _run(_executable, ["serve", $"--https={httpsPort}", "off"], TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        DiagnosticLog.Log($"[RemoteAccess] tailscale serve {httpsPort} off: {(result is { } r ? "exit " + r.ExitCode : "not started")}");
    }

    /// <summary>What <paramref name="httpsPort"/> is used for, seen from the loopback port <paramref name="port"/>.</summary>
    /// <param name="host">The <c>name:port</c> it is shared under; null for any.</param>
    /// <param name="toShare">Asked to share it: a port that another program listens on is <c>Taken</c>, not <c>Free</c>.</param>
    public async Task<TailscaleShare> ShareAsync(int httpsPort, int port, string? host, CancellationToken ct, bool toShare = false) =>
        (await SharesAsync([(httpsPort, host)], port, ct, toShare).ConfigureAwait(false))[0];

    /// <summary>The same for several ports, from one answer.</summary>
    public async Task<TailscaleShare[]> SharesAsync(IReadOnlyList<(int HttpsPort, string? Host)> asked, int port, CancellationToken ct, bool toShare = false)
    {
        if (await ServeStatusAsync(ct).ConfigureAwait(false) is not { } said) return [.. asked.Select(_ => TailscaleShare.Unknown)];
        return [.. asked.Select(a => ParseShare(said, a.HttpsPort, port, a.Host) is var share
            && toShare && share == TailscaleShare.Free && IsListenedOnByAnother(said, a.HttpsPort) ? TailscaleShare.Taken : share)];
    }

    /// <summary>
    /// Reads <c>serve status --json</c>: <c>TCP</c> by port, <c>Web</c> and <c>AllowFunnel</c> by <c>name:port</c>, and the same once more
    /// for each command that serves in the foreground. Whatever is not exactly ours is somebody else's.
    /// Tailscale has one entry for each name, so what another name shares does not stand in the way of <paramref name="host"/>.
    /// </summary>
    internal static TailscaleShare ParseShare(string stdout, int httpsPort, int port, string? host = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Null) return TailscaleShare.Free;
            if (root.ValueKind != JsonValueKind.Object) return TailscaleShare.Unknown;
            if (Members(root, "Foreground").Any(f => Uses(f.Value, httpsPort))) return TailscaleShare.Taken;
            if (!Uses(root, httpsPort)) return TailscaleShare.Free;

            var tcp = Members(root, "TCP").Where(p => p.Name == httpsPort.ToString()).ToList();
            var web = Members(root, "Web").Where(p => IsPort(p.Name, httpsPort)).ToList();
            var funnel = Members(root, "AllowFunnel").Any(p => IsPort(p.Name, httpsPort) && p.Value.ValueKind != JsonValueKind.False);
            if (funnel || tcp.Count != 1 || web.Count == 0
                || !Members(tcp[0].Value).All(m => m.Name == "HTTPS" && m.Value.ValueKind == JsonValueKind.True)) return TailscaleShare.Taken;
            if (host is not null)
            {
                web = web.Where(p => p.Name.Equals(host, StringComparison.OrdinalIgnoreCase)).ToList();
                if (web.Count == 0) return TailscaleShare.Free;
            }
            if (web.Count != 1) return TailscaleShare.Taken;
            var handlers = Members(web[0].Value, "Handlers").ToList();
            return handlers is [{ Name: "/" } only] && Members(only.Value).ToList() is [{ Name: "Proxy" } proxy]
                && proxy.Value.ValueKind == JsonValueKind.String && proxy.Value.GetString()!.TrimEnd('/') == $"http://127.0.0.1:{port}"
                ? TailscaleShare.Ours : TailscaleShare.Taken;
        }
        catch (JsonException)
        {
            return TailscaleShare.Unknown;
        }
    }

    private static bool Uses(JsonElement config, int httpsPort) =>
        Members(config, "TCP").Any(p => p.Name == httpsPort.ToString())
        || Members(config, "Web").Any(p => IsPort(p.Name, httpsPort))
        || Members(config, "AllowFunnel").Any(p => IsPort(p.Name, httpsPort) && p.Value.ValueKind != JsonValueKind.False);

    private static bool IsPort(string hostPort, int port) => hostPort.EndsWith($":{port}", StringComparison.Ordinal);

    private static IEnumerable<JsonProperty> Members(JsonElement e) => e.ValueKind == JsonValueKind.Object ? e.EnumerateObject() : [];

    private static IEnumerable<JsonProperty> Members(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? Members(v) : [];

    internal static bool IsDnsName(string s) =>
        s.Length <= 253 && s.Split('.').All(l => l.Length is > 0 and <= 63 && l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        && s.Contains('.');

    private static async Task<(int, string)?> RunProcessAsync(string fileName, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process? process;
        try { process = Process.Start(psi); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            return null;
        }
        if (process is null) return null;
        using (process)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
                var stderr = process.StandardError.ReadToEndAsync(cts.Token);
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                var text = await stdout.ConfigureAwait(false);
                if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(text)) text = await stderr.ConfigureAwait(false);
                return (process.ExitCode, text.Length > 1_000_000 ? text[..1_000_000] : text);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (-1, "");
            }
        }
    }
}
