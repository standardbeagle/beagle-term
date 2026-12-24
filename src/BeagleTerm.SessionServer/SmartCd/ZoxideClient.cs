using System.Diagnostics;
using System.Globalization;

namespace BeagleTerm.SessionServer.SmartCd;

/// <summary>
/// The host's own <c>zoxide</c>, used as the smart <c>cd</c>'s database when it is installed (docs/features/smart-cd.md):
/// <c>zoxide query</c> to jump, <c>zoxide query -l -s</c> to list, <c>zoxide add</c> on every directory change. The user's
/// zoxide history then works in and out of BeagleTerm alike. Nothing here installs it: a host without it uses the
/// built-in <see cref="FrecencyStore"/>.
///
/// <para>
/// Every run is bounded (<see cref="RunTimeout"/>) and honours the caller's token, killing the process: a Tab
/// completion that was superseded must not leave a zoxide running. Arguments go through <see cref="ProcessStartInfo.ArgumentList"/>
/// after <c>--</c>, so a keyword is never an option and never shell text.
/// </para>
/// </summary>
internal sealed class ZoxideClient
{
    internal static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(2);

    /// <summary>The <c>zoxide</c> executable this client runs.</summary>
    public string Executable { get; }

    public ZoxideClient(string executable) => Executable = executable;

    /// <summary>
    /// The <c>zoxide</c> on <paramref name="pathVariable"/> (the daemon's PATH, which carries the user's shell PATH once
    /// the probe applied it), or null when there is none.
    /// </summary>
    internal static string? Locate(string? pathVariable)
    {
        if (string.IsNullOrEmpty(pathVariable)) return null;
        var names = OperatingSystem.IsWindows() ? new[] { "zoxide.exe", "zoxide.cmd", "zoxide.bat" } : ["zoxide"];
        foreach (var dir in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { /* a PATH entry that is not a path */ }
            }
        }
        return null;
    }

    /// <summary>The best directory for <paramref name="keywords"/> that is not <paramref name="exclude"/>; null for none.</summary>
    public async Task<string?> QueryAsync(IReadOnlyList<string> keywords, string? exclude, CancellationToken ct)
    {
        var args = new List<string> { "query" };
        if (!string.IsNullOrEmpty(exclude)) { args.Add("--exclude"); args.Add(exclude); }
        args.Add("--");
        args.AddRange(keywords);
        var (code, stdout) = await RunAsync(args, ct).ConfigureAwait(false);
        if (code != 0) return null;
        var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return string.IsNullOrEmpty(line) ? null : line;
    }

    /// <summary>Every match for <paramref name="keywords"/> with its score, best first (<c>zoxide query -l -s</c>).</summary>
    public async Task<IReadOnlyList<FrecencyMatch>> ListAsync(IReadOnlyList<string> keywords, string? exclude, int limit, CancellationToken ct)
    {
        var args = new List<string> { "query", "--list", "--score" };
        if (!string.IsNullOrEmpty(exclude)) { args.Add("--exclude"); args.Add(exclude); }
        args.Add("--");
        args.AddRange(keywords);
        var (code, stdout) = await RunAsync(args, ct).ConfigureAwait(false);
        if (code != 0) return [];
        return ParseList(stdout, limit);
    }

    /// <summary>Records a visit (<c>zoxide add</c>). zoxide applies its own exclusions (<c>_ZO_EXCLUDE_DIRS</c>).</summary>
    public async Task<bool> AddAsync(string path, CancellationToken ct)
    {
        var (code, _) = await RunAsync(["add", "--", path], ct).ConfigureAwait(false);
        return code == 0;
    }

    /// <summary>Reads <c>zoxide query -l -s</c>: one <c>  &lt;score&gt; &lt;path&gt;</c> per line.</summary>
    internal static IReadOnlyList<FrecencyMatch> ParseList(string stdout, int limit)
    {
        var result = new List<FrecencyMatch>();
        foreach (var raw in stdout.Split('\n'))
        {
            if (result.Count >= limit) break;
            var line = raw.Trim('\r', ' ', '\t');
            if (line.Length == 0) continue;
            var space = line.IndexOfAny([' ', '\t']);
            if (space <= 0) continue;
            if (!double.TryParse(line[..space], NumberStyles.Float, CultureInfo.InvariantCulture, out var score)) continue;
            var path = line[(space + 1)..].Trim();
            if (path.Length > 0) result.Add(new FrecencyMatch(path, score));
        }
        return result;
    }

    private async Task<(int Code, string Stdout)> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(Executable))
        {
            WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RunTimeout);
        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process is null) return (-1, "");
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var text = await stdout.ConfigureAwait(false);
            _ = await stderr.ConfigureAwait(false);
            return (process.ExitCode, text);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            if (ct.IsCancellationRequested) throw;
            ServerLog.Log($"smart cd: zoxide {args[0]} gave no answer in {RunTimeout.TotalSeconds:0}s; skipped");
            return (-1, "");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            Kill(process);
            ServerLog.Log($"smart cd: zoxide could not run: {ex.GetType().Name}");
            return (-1, "");
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void Kill(Process? process)
    {
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
        catch (Exception) { /* already gone */ }
    }
}
