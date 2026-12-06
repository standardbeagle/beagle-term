using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>A running web host, from its <c>web.json</c>.</summary>
internal sealed record WebHostInfo(int Pid, int Port, string Url);

/// <summary>
/// The desktop window's view of this instance's web host (<c>beagle-web</c>): is one running (its
/// <c>web.json</c>, with a live pid), start one, and talk to it over <c>web.sock</c>. Starting is the user's
/// act in Settings; the host then runs on its own (it outlives the window, like <c>beaglectl web start</c>).
/// </summary>
internal sealed class WebHostControl
{
    /// <summary>Overrides the port a started host binds (tests); else <c>WebHostOptions.DefaultPort</c> (5290).</summary>
    public const string PortEnvVar = "BEAGLE_WEB_PORT";
    public const int DefaultPort = 5290;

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
            if (!IsAlive(pid) || port is <= 0 or > 65535) return null;
            return new WebHostInfo(pid, port, $"http://127.0.0.1:{port}/");
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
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
        var port = int.TryParse(Environment.GetEnvironmentVariable(PortEnvVar), out var p) && p is > 0 and <= 65535 ? p : DefaultPort;

        var psi = new ProcessStartInfo(target.FileName) { UseShellExecute = false, CreateNoWindow = true };
        if (target.Dll is { } dll) psi.ArgumentList.Add(dll);
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(port.ToString());
        if (allowHost is not null)
        {
            psi.ArgumentList.Add("--allow-host");
            psi.ArgumentList.Add(allowHost);
        }
        psi.ArgumentList.Add("--wwwroot");
        psi.ArgumentList.Add(Path.Combine(baseDirectory, "wwwroot"));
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
