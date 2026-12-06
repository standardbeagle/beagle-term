using System.Diagnostics;
using System.Text.Json;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>What <c>tailscale status --json</c> says about this machine.</summary>
/// <param name="State"><c>missing</c> (no tailscale), <c>stopped</c> (installed, not connected) or <c>running</c>.</param>
/// <param name="DnsName">This machine's MagicDNS name (<c>box.tailnet.ts.net</c>, no trailing dot), when running.</param>
internal sealed record TailscaleState(string State, string? DnsName);

/// <summary>Runs one command; null when the executable could not be started at all.</summary>
internal delegate Task<(int ExitCode, string Stdout)?> CommandRunner(string fileName, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct);

/// <summary>
/// The tailscale CLI, for Settings → Remote access (DESIGN.md: "Settings detects <c>tailscale status --json</c>
/// and runs serve only when the user clicks"). Detection only reads. <see cref="ServeAsync"/> is the one call
/// that changes anything, and only the user's click reaches it. <c>BEAGLE_TAILSCALE</c> names the executable
/// (the E2E suite points it at a fake that records its arguments; no test ever runs the real one).
/// </summary>
internal sealed class TailscaleCli
{
    public const string ExecutableEnvVar = "BEAGLE_TAILSCALE";
    public const int ServePort = 8443;

    private readonly CommandRunner _run;
    private readonly string _executable;

    public TailscaleCli(CommandRunner? run = null, string? executable = null)
    {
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
    /// <c>tailscale serve --bg --https=8443 http://127.0.0.1:&lt;port&gt;</c>: publishes the loopback web host on
    /// the tailnet with a real certificate. Only ever called from the user's click.
    /// </summary>
    public async Task<bool> ServeAsync(int port, CancellationToken ct)
    {
        if (port is <= 0 or > 65535) return false;
        var result = await _run(_executable, ["serve", "--bg", $"--https={ServePort}", $"http://127.0.0.1:{port}"],
            TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        DiagnosticLog.Log($"[RemoteAccess] tailscale serve for 127.0.0.1:{port}: {(result is { } r ? "exit " + r.ExitCode : "not started")}");
        return result is { ExitCode: 0 };
    }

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
                _ = process.StandardError.ReadToEndAsync(cts.Token);
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                var text = await stdout.ConfigureAwait(false);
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
