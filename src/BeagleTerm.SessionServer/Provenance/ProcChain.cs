using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace BeagleTerm.SessionServer.Provenance;

/// <summary>One process on a chain: its pid, its parent, its command name, and the provenance variables it carries.</summary>
internal sealed record ProcStep(int Pid, int ParentPid, string Comm, IReadOnlyDictionary<string, string> Env)
{
    public string? Get(string key) => Env.TryGetValue(key, out var v) ? v : null;
}

/// <summary>
/// Reads a process and its ancestors on a Linux host: pid, parent, command name and the few environment variables
/// that say where a process came from (<see cref="Keys"/>). ONE implementation for every host — a POSIX sh script
/// (<see cref="Script"/>) fed on stdin to <c>sh -s -- &lt;pid&gt;…</c> — so the daemon's own host and a host reached
/// only by ssh are read the same way, and <see cref="Parse"/> is the one reader of its output.
///
/// <para>Read-only, bounded: at most <see cref="MaxHops"/> ancestors per start pid, only the listed variables, never
/// the command line (it may hold secrets). A process of another user cannot be read (its <c>environ</c> is not
/// readable) and simply carries no variables. A host without <c>/proc</c> (macOS) prints nothing.</para>
/// </summary>
internal static class ProcChain
{
    internal const int MaxHops = 32;
    internal const int MaxValueChars = 512;
    internal static readonly TimeSpan LocalTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The variables read; nothing else of a process's environment leaves its host.</summary>
    internal static readonly string[] Keys =
        [OriginStamp.EnvVar, "BEAGLE_PROCESS_ID", OriginStamp.LabelsEnvVar, "SSH_CLIENT", "SSH_CONNECTION"];

    /// <summary>
    /// The probe. Arguments are start pids (anything not all digits is skipped). <c>PROVENANCE_PROC</c> points it at
    /// another proc root (tests). Output: <c>B &lt;start&gt;</c>, then per process <c>P &lt;pid&gt; &lt;ppid&gt; &lt;comm&gt;</c>
    /// followed by its <c>E &lt;KEY&gt;=&lt;value&gt;</c> lines.
    /// </summary>
    internal static readonly string Script =
        "R=${PROVENANCE_PROC:-/proc}\n" +
        "for s in \"$@\"; do\n" +
        "  case $s in ''|*[!0-9]*) continue;; esac\n" +
        "  echo \"B $s\"\n" +
        "  p=$s; n=0\n" +
        $"  while [ \"$p\" -gt 1 ] 2>/dev/null && [ $n -lt {MaxHops} ]; do\n" +
        "    st=$(cat \"$R/$p/stat\" 2>/dev/null) || break\n" +
        "    [ -n \"$st\" ] || break\n" +
        "    rest=${st##*\") \"}\n" +
        "    pp=$(echo \"$rest\" | cut -d' ' -f2)\n" +
        "    c=$(head -n1 \"$R/$p/comm\" 2>/dev/null)\n" +
        "    echo \"P $p $pp $c\"\n" +
        "    tr '\\000' '\\n' < \"$R/$p/environ\" 2>/dev/null | grep -E '^(" + string.Join('|', Keys) + ")=' | sed 's/^/E /'\n" +
        "    p=$pp; n=$((n+1))\n" +
        "  done\n" +
        "done\n";

    /// <summary>The probe's output as one chain per start pid, nearest first. Malformed lines are skipped.</summary>
    public static IReadOnlyList<IReadOnlyList<ProcStep>> Parse(string? output) => ParseStarts(output).Select(c => c.Chain).ToList();

    /// <summary>
    /// The probe's output by start pid: the chain each <c>B &lt;start&gt;</c> line opens, empty for a process that is gone.
    /// A start pid the probe printed twice keeps its first chain.
    /// </summary>
    public static IReadOnlyDictionary<int, IReadOnlyList<ProcStep>> ParseByStart(string? output)
    {
        var byStart = new Dictionary<int, IReadOnlyList<ProcStep>>();
        foreach (var (start, chain) in ParseStarts(output))
            if (start > 0) byStart.TryAdd(start, chain);
        return byStart;
    }

    private static List<(int Start, IReadOnlyList<ProcStep> Chain)> ParseStarts(string? output)
    {
        var chains = new List<(int Start, IReadOnlyList<ProcStep> Chain)>();
        if (string.IsNullOrEmpty(output)) return chains;
        List<ProcStep>? chain = null;
        (int Pid, int Ppid, string Comm)? at = null;
        Dictionary<string, string>? env = null;

        void Flush()
        {
            if (at is { } a && chain is not null && chain.Count < MaxHops) chain.Add(new ProcStep(a.Pid, a.Ppid, a.Comm, env!));
            at = null;
            env = null;
        }

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("B ", StringComparison.Ordinal))
            {
                Flush();
                chain = [];
                chains.Add((int.TryParse(line.AsSpan(2), out var start) ? start : 0, chain));
            }
            else if (line.StartsWith("P ", StringComparison.Ordinal) && chain is not null)
            {
                Flush();
                var parts = line.Split(' ', 4);
                if (parts.Length >= 3 && int.TryParse(parts[1], out var pid) && int.TryParse(parts[2], out var ppid) && pid > 0)
                {
                    at = (pid, ppid, Clean(parts.Length == 4 ? parts[3] : "", 64));
                    env = new Dictionary<string, string>(StringComparer.Ordinal);
                }
            }
            else if (line.StartsWith("E ", StringComparison.Ordinal) && env is not null)
            {
                var kv = line[2..];
                var eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                var key = kv[..eq];
                if (Array.IndexOf(Keys, key) >= 0) env.TryAdd(key, Clean(kv[(eq + 1)..], MaxValueChars));
            }
        }
        Flush();
        return chains;
    }

    private static string Clean(string s, int max)
    {
        var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length > max ? t[..max] : t;
    }

    /// <summary>Runs the probe on THIS host. Empty on a host it cannot run on (Windows) or on failure.</summary>
    public static async Task<IReadOnlyList<IReadOnlyList<ProcStep>>> ReadLocalAsync(IReadOnlyList<int> pids, CancellationToken ct,
        string? procRoot = null)
    {
        if (OperatingSystem.IsWindows() || pids.Count == 0) return [];
        var output = await RunShAsync("sh", ["-s", "--", .. pids.Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            Script, LocalTimeout, ct, procRoot is null ? null : new Dictionary<string, string> { ["PROVENANCE_PROC"] = procRoot }).ConfigureAwait(false);
        return Parse(output);
    }

    /// <summary>Runs a program with <paramref name="stdin"/> as its input; its stdout (bounded), or null when it failed.</summary>
    internal static async Task<string?> RunShAsync(string file, IReadOnlyList<string> args, string stdin, TimeSpan timeout, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null, int maxChars = 256 * 1024)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(file))
        {
            WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = BeagleTerm.Utilities.ProcessRunner.StdinEncoding,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
        Process process;
        try { process = Process.Start(psi) ?? throw new Win32Exception(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException) { return null; }
        using (process)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                var read = ReadBoundedAsync(process.StandardOutput, maxChars);
                _ = process.StandardError.ReadToEndAsync(cts.Token);
                await process.StandardInput.WriteAsync(stdin.AsMemory(), cts.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                return await read.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception kx) when (kx is InvalidOperationException or Win32Exception) { }
                ct.ThrowIfCancellationRequested();
                return null;
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        var buf = new char[8192];
        int n;
        while ((n = await reader.ReadAsync(buf.AsMemory()).ConfigureAwait(false)) > 0)
            if (sb.Length < maxChars) sb.Append(buf, 0, Math.Min(n, maxChars - sb.Length));
        return sb.ToString();
    }
}
