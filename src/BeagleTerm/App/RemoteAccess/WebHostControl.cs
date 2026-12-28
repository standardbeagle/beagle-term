using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>A running web host, from its <c>web.json</c>.</summary>
/// <param name="PagesHost">The address it serves dev servers' pages for (<c>name:port</c>); null when it serves none.</param>
/// <param name="PagesPort">The loopback port it has for them.</param>
/// <param name="SeveralPages">It also uses the other addresses that are on record (<see cref="PhonePagesChoice.MoreHosts"/>), as soon as they are.</param>
internal sealed record WebHostInfo(int Pid, int Port, string Url, string? PagesHost = null, int? PagesPort = null, bool SeveralPages = false);

/// <summary>
/// A web host that ended without being stopped: its pid, the arguments it ran with, and why it ended when it could
/// say (<c>ended</c> in web.json; null when it was killed from outside or the computer went down).
/// </summary>
internal sealed record DeadWebHost(int Pid, IReadOnlyList<string> Args, string? Ended);

/// <summary>
/// The desktop window's view of this instance's web host (<c>beagle-web</c>): is one running (its
/// <c>web.json</c>, with a live pid), start one, and talk to it over <c>web.sock</c>. Starting is the user's
/// act in Settings; the host then runs on its own (it outlives the window, like <c>bctl web start</c>).
/// </summary>
internal sealed class WebHostControl
{
    /// <summary>Overrides the port a started host binds (tests); else <c>WebHostOptions.DefaultPort</c> (5290).</summary>
    public const string PortEnvVar = "BEAGLE_WEB_PORT";
    public const int DefaultPort = 5290;

    /// <summary>The port <see cref="StartAsync"/> gives a host.</summary>
    public static int StartPort =>
        int.TryParse(Environment.GetEnvironmentVariable(PortEnvVar), out var p) && p is > 0 and <= 65535 ? p : DefaultPort;

    private readonly string _infoPath;
    private readonly string _socketPath;

    public WebHostControl(string infoPath, string socketPath)
    {
        _infoPath = infoPath;
        _socketPath = socketPath;
    }

    public static WebHostControl ForThisInstance()
    {
        var settings = PathSettings.Current;
        return new WebHostControl(BeagleTermPaths.WebInfoPathFor(BeagleTermPaths.InstanceName, settings),
            WebControlClient.PathFor(settings));
    }

    public string SocketPath => _socketPath;

    /// <summary>The running host, or null (no web.json, unreadable, or its process is gone).</summary>
    public WebHostInfo? Running()
    {
        try
        {
            if (!File.Exists(_infoPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(_infoPath));
            var r = doc.RootElement;
            var pid = r.GetProperty("pid").GetInt32();
            var port = r.GetProperty("port").GetInt32();
            if (!IsAlive(pid, StartedAt(r)) || port is <= 0 or > 65535) return null;
            string? pagesHost = null;
            int? pagesPort = null;
            var several = false;
            if (r.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Object)
            {
                (pagesHost, pagesPort) = (pages.GetProperty("host").GetString(), pages.GetProperty("port").GetInt32());
                several = pages.TryGetProperty("several", out var more) && more.ValueKind == JsonValueKind.True;
            }
            return new WebHostInfo(pid, port, $"http://127.0.0.1:{port}/", pagesHost, pagesPort, several);
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    /// <summary>The arguments the running host was started with (web.json's <c>args</c>); null when none is running.</summary>
    public IReadOnlyList<string>? RunningArgs()
    {
        if (Running() is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_infoPath));
            if (!doc.RootElement.TryGetProperty("args", out var a) || a.ValueKind != JsonValueKind.Array) return [];
            return a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// A host that ended without being stopped; null when there is none. Every stop removes
    /// web.json (the host's own, and <see cref="Stop"/> after a kill), so a web.json whose process is gone names a
    /// host that crashed, was ended by the system or went down with the computer. A web.json with no <c>args</c>
    /// (an older build) is not guessed at.
    /// </summary>
    public DeadWebHost? Died()
    {
        try
        {
            if (!File.Exists(_infoPath) || Running() is not null) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(_infoPath));
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("pid", out var pid) || !pid.TryGetInt32(out var id)
                || IsAlive(id, StartedAt(r))
                || !r.TryGetProperty("args", out var a) || a.ValueKind != JsonValueKind.Array) return null;
            var args = a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();
            var ended = r.TryGetProperty("ended", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            return new DeadWebHost(id, args, ended is { Length: > 200 } ? ended[..200] : ended);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Stops the running host: its own stop first (the exit event on Windows, SIGTERM elsewhere), so it releases
    /// its lock and removes web.json; a kill after <paramref name="grace"/>. Returns the pid it stopped, or null
    /// when none was running.
    /// </summary>
    public int? Stop(TimeSpan grace)
    {
        if (Running() is not { } host) return null;
        Process p;
        try { p = Process.GetProcessById(host.Pid); }
        catch (ArgumentException) { return null; }
        using (p)
        {
            var asked = OperatingSystem.IsWindows() ? WebHostExitEvent.Request(host.Pid) : SigTerm(host.Pid);
            if (!asked || !p.WaitForExit(grace))
            {
                try { p.Kill(); p.WaitForExit(5000); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                // A killed host leaves web.json behind, which would read as one that died (Died).
                if (Running() is null)
                {
                    try { File.Delete(_infoPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        return host.Pid;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);

    private static bool SigTerm(int pid)
    {
        try { return Kill(pid, 15) == 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    /// <summary>When the host published web.json, or null (an older build, or not a time).</summary>
    private static DateTimeOffset? StartedAt(JsonElement info) =>
        info.TryGetProperty("startedAt", out var s) && s.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(s.GetString(), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : null;

    /// <summary>
    /// True when <paramref name="pid"/> is still the process that published web.json. One that started after
    /// <paramref name="publishedAt"/> has only reused the pid (a minute's slack for a clock set in between).
    /// </summary>
    private static bool IsAlive(int pid, DateTimeOffset? publishedAt)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            if (publishedAt is not { } at) return true;
            try { return p.StartTime.ToUniversalTime() <= at.UtcDateTime.AddMinutes(1); }
            catch (System.ComponentModel.Win32Exception) { return true; }   // cannot be asked: do not call it dead
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Starts <c>beagle-web</c> for <paramref name="allowHost"/> (the tailscale name with :8443, or null for
    /// loopback only) and waits up to 15 s for it to publish web.json. Returns the host, or an error in words.
    /// </summary>
    public async Task<(WebHostInfo? Host, string? Error)> StartAsync(string? allowHost, CancellationToken ct)
    {
        if (Running() is { } already) return (already, null);
        var baseDirectory = AppContext.BaseDirectory;
        if (WebHostLauncher.Locate(baseDirectory, File.Exists, OperatingSystem.IsWindows()) is not { } target)
            return (null, WebHostLauncher.NotInstalled);

        var args = new List<string> { "--port", StartPort.ToString() };
        if (allowHost is not null)
        {
            args.Add("--allow-host");
            args.Add(allowHost);
        }
        args.Add("--wwwroot");
        args.Add(Path.Combine(baseDirectory, "wwwroot"));
        // Said on the command line, not only inherited: a host that an install or update restarts from its
        // recorded arguments must come back in the same instance.
        if (!BeagleTermPaths.IsDefaultInstance)
        {
            args.Add("--instance");
            args.Add(BeagleTermPaths.InstanceName);
        }
        return await StartWithArgsAsync(target, args, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts <c>beagle-web</c> with exactly <paramref name="args"/> — the ones a stopped host published in its
    /// web.json — and waits for it as <see cref="StartAsync"/> does.
    /// </summary>
    public async Task<(WebHostInfo? Host, string? Error)> StartWithArgsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (Running() is { } already) return (already, null);
        if (WebHostLauncher.Locate(AppContext.BaseDirectory, File.Exists, OperatingSystem.IsWindows()) is not { } target)
            return (null, WebHostLauncher.NotInstalled);
        return await StartWithArgsAsync(target, args, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the running host and starts it with the arguments it had, so that it reads what it is told outside of them
    /// (<see cref="PhonePagesChoice"/>). Phones lose their connection for as long as that takes.
    /// </summary>
    public async Task<(WebHostInfo? Host, string? Error)> RestartAsync(CancellationToken ct)
    {
        var args = RunningArgs();
        // No host, or one that did not say: started without them it would answer to no name but 127.0.0.1.
        if (args is { Count: 0 }) return (Running(), "The web host did not say how it was started. Stop it and start it again.");
        if (args is not null) await Task.Run(() => Stop(TimeSpan.FromSeconds(10)), ct).ConfigureAwait(false);
        else if (_lastArgs is null) return (null, "The web host is not running.");
        _lastArgs = args ?? _lastArgs;
        return await StartWithArgsAsync(_lastArgs, ct).ConfigureAwait(false);
    }

    /// <summary>What the last restart started: a host that did not come up says nothing itself.</summary>
    private IReadOnlyList<string>? _lastArgs;

    private async Task<(WebHostInfo? Host, string? Error)> StartWithArgsAsync(WebHostLauncher.Target target,
        IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(target.FileName) { UseShellExecute = false, CreateNoWindow = true };
        if (target.Dll is { } dll) psi.ArgumentList.Add(dll);
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("not started");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            DiagnosticLog.Log($"[RemoteAccess] beagle-web did not start: {ex.GetType().Name}");
            return (null, "The web host add-on could not be started.");
        }

        using (process)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (Running() is { } host) return (host, null);
                if (process.HasExited)
                    return (null, WebHostLauncher.Explain(process.ExitCode) ?? "The web host add-on stopped.");
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
        return (null, "The web host add-on did not start in time.");
    }

    /// <summary>A fresh pairing code from the running host, or null.</summary>
    public async Task<(string Code, string ExpiresAt)?> CreateCodeAsync(CancellationToken ct)
    {
        var reply = await WebControlClient.CallAsync(_socketPath, new { method = "code.create" }, ct).ConfigureAwait(false);
        if (reply is not { } r || !r.TryGetProperty("code", out var code) || code.GetString() is not { } c) return null;
        return (c, r.TryGetProperty("expiresAt", out var e) ? e.GetString() ?? "" : "");
    }

    /// <summary>How many sockets each connected device has; empty when no host answers.</summary>
    public async Task<IReadOnlyDictionary<string, int>> ConnectedAsync(CancellationToken ct)
    {
        var reply = await WebControlClient.CallAsync(_socketPath, new { method = "devices.connected" }, ct).ConfigureAwait(false);
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        if (reply is { } r && r.TryGetProperty("connected", out var c) && c.ValueKind == JsonValueKind.Object)
            foreach (var p in c.EnumerateObject())
                if (p.Value.TryGetInt32(out var n)) map[p.Name] = n;
        return map;
    }

    /// <summary>Asks the running host to give a device's open sockets its new scopes. False when no host answered.</summary>
    public async Task<bool> RescopeAsync(string deviceId, CancellationToken ct)
    {
        var reply = await WebControlClient.CallAsync(_socketPath, new { method = "device.rescope", id = deviceId }, ct).ConfigureAwait(false);
        return reply is { } r && r.TryGetProperty("rescoped", out _);
    }

    /// <summary>
    /// Asks the running host to send a device a test push now. Null when no host answered; else the host's answer
    /// (<c>{sent, status}</c> or <c>{error, status?}</c>).
    /// </summary>
    public async Task<JsonElement?> TestPushAsync(string deviceId, CancellationToken ct) =>
        await WebControlClient.CallAsync(_socketPath, new { method = "push.test", id = deviceId }, ct).ConfigureAwait(false);

    /// <summary>Asks the running host to revoke a device and cut its sockets. False when no host answered.</summary>
    public async Task<bool> RevokeAsync(string deviceId, CancellationToken ct)
    {
        var reply = await WebControlClient.CallAsync(_socketPath, new { method = "device.revoke", id = deviceId }, ct).ConfigureAwait(false);
        return reply is { } r && r.TryGetProperty("revoked", out _);
    }
}
