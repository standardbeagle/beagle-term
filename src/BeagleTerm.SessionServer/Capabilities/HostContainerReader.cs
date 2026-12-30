using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Containers;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// The host's running containers and each one's limits, from its container runtime: <c>docker</c>, else
/// <c>podman</c> (same CLI). Two bounded calls, no shell: <c>stats --no-stream --format "{{json .}}"</c> for
/// what each uses, then <c>inspect</c> for its limits (<c>NanoCpus</c>, else <c>CpuQuota</c>/<c>CpuPeriod</c>;
/// <c>Memory</c>). A runtime that is absent, refuses (no access to its socket) or does not answer in time
/// yields null — no container group, never an error. A reading is reused for <see cref="CacheFor"/>:
/// <c>stats</c> samples for about two seconds, and several windows may ask at once.
/// </summary>
internal sealed class HostContainerReader
{
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);
    internal const int MaxContainers = 200;
    private const int MaxOutputChars = 1024 * 1024;

    private static readonly string[] Runtimes = ["docker", "podman"];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _time;
    private (DateTimeOffset At, HostContainers? Value)? _cached;

    /// <summary>Test seam: how a runtime command runs (program, args) → (exit code, stdout), null when it could not start or timed out.</summary>
    internal Func<string, IReadOnlyList<string>, CancellationToken, Task<(int Exit, string Stdout)?>> Run { get; init; } =
        (program, args, ct) => RunAsync(program, args, CallTimeout, ct);

    public HostContainerReader(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public async Task<HostContainers?> ReadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            if (_cached is { } c && now - c.At < CacheFor) return c.Value;
            HostContainers? value = null;
            foreach (var runtime in Runtimes)
            {
                value = await ReadWithAsync(runtime, ct).ConfigureAwait(false);
                if (value is not null) break;
            }
            _cached = (now, value);
            return value;
        }
        finally { _gate.Release(); }
    }

    private async Task<HostContainers?> ReadWithAsync(string runtime, CancellationToken ct)
    {
        var stats = await Run(runtime, ["stats", "--no-stream", "--format", "{{json .}}"], ct).ConfigureAwait(false);
        if (stats is not { Exit: 0 } s) return null;
        var rows = ParseStats(s.Stdout);
        var limits = new Dictionary<string, (double? Cpu, long? Mem)>(StringComparer.Ordinal);
        if (rows.Count > 0)
        {
            var inspect = await Run(runtime,
                ["inspect", "--format", "{{.Id}}|{{.HostConfig.NanoCpus}}|{{.HostConfig.CpuQuota}}|{{.HostConfig.CpuPeriod}}|{{.HostConfig.Memory}}",
                 .. rows.Select(r => r.Id)], ct).ConfigureAwait(false);
            if (inspect is { Exit: 0 } i) limits = ParseInspect(i.Stdout);
        }
        var items = rows.Select(r =>
        {
            var lim = limits.FirstOrDefault(kv => kv.Key.StartsWith(r.Id, StringComparison.Ordinal) || r.Id.StartsWith(kv.Key, StringComparison.Ordinal)).Value;
            return new HostContainer(r.Id.Length > 12 ? r.Id[..12] : r.Id, r.Name, r.CpuCores, r.MemMb, lim.Cpu, lim.Mem);
        }).ToList();
        return new HostContainers(runtime, _time.GetUtcNow().ToUnixTimeMilliseconds(), items);
    }

    /// <summary>
    /// One line per container, each a JSON object, with what <see cref="ContainerRules"/> needs to know of it.
    /// </summary>
    internal const string FactsFormat =
        """{"id":{{json .Id}},"name":{{json .Name}},"pid":{{json .State.Pid}},"started":{{json .State.StartedAt}},"labels":{{json .Config.Labels}},"restart":{{json .HostConfig.RestartPolicy.Name}},"network":{{json .HostConfig.NetworkMode}},"attached":{{json .Config.AttachStdout}},"mounts":{{json .Mounts}}}""";

    /// <summary>
    /// The running containers with their labels, restart policy, main process and named volumes, and the runtime that has them.
    /// Runtime null: there is none here. Running null: it is there and did not say, or not of all — which is not "none".
    /// </summary>
    public async Task<(string? Runtime, IReadOnlyList<ContainerFacts>? Running)> RunningAsync(CancellationToken ct)
    {
        foreach (var runtime in Runtimes)
        {
            if (await Run(runtime, ["ps", "-q", "--no-trunc"], ct).ConfigureAwait(false) is not { } ps) continue;
            if (ps.Exit != 0) return (runtime, null);
            var ids = ps.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (ids.Length == 0) return (runtime, []);
            var facts = await Run(runtime, ["inspect", "--type", "container", "--format", FactsFormat, .. ids], ct).ConfigureAwait(false) is { } inspect
                ? ParseFacts(inspect.Stdout) : [];
            return (runtime, facts.Count == ids.Length ? facts : null);
        }
        return (null, null);
    }

    internal static List<ContainerFacts> ParseFacts(string text)
    {
        var all = new List<ContainerFacts>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var o = doc.RootElement;
                if (o.ValueKind != JsonValueKind.Object || Str(o, "id") is not { Length: > 0 } id || Str(o, "name")?.TrimStart('/') is not { Length: > 0 } name) continue;
                var labels = new Dictionary<string, string>(StringComparer.Ordinal);
                if (o.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Object)
                    foreach (var p in l.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.String) labels[p.Name] = p.Value.GetString()!;
                var volumes = o.TryGetProperty("mounts", out var m) && m.ValueKind == JsonValueKind.Array
                    ? m.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object && Str(v, "Type") == "volume").Select(v => Str(v, "Name")).OfType<string>()
                        .Where(v => !IsMadeUpName(v)).ToList()
                    : [];
                all.Add(new ContainerFacts(id, name,
                    o.TryGetProperty("pid", out var pid) && pid.ValueKind == JsonValueKind.Number && pid.TryGetInt32(out var n) ? n : 0,
                    // A year 1 stands for "never" in both runtimes.
                    DateTimeOffset.TryParse(Str(o, "started"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at.Year > 1 ? at : null,
                    labels, Str(o, "restart") is { Length: > 0 } restart ? restart : "no", Str(o, "network") == "host",
                    o.TryGetProperty("attached", out var a) && a.ValueKind == JsonValueKind.True, volumes));
            }
            catch (JsonException) { }
        }
        return all;
    }

    /// <summary>A volume nobody named has 64 hex digits for a name.</summary>
    private static bool IsMadeUpName(string volume) => volume.Length == 64 && volume.All(char.IsAsciiHexDigit);

    internal readonly record struct StatsRow(string Id, string Name, double? CpuCores, long? MemMb);

    /// <summary>
    /// One JSON object per line. docker writes <c>ID</c>, <c>Name</c>, <c>CPUPerc</c> ("12.5%", of ONE core) and
    /// <c>MemUsage</c> ("21.3MiB / 15.5GiB"); podman's lower-case spellings are read too.
    /// </summary>
    internal static List<StatsRow> ParseStats(string text)
    {
        var rows = new List<StatsRow>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] != '{' || rows.Count >= MaxContainers) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var o = doc.RootElement;
                var id = Str(o, "ID", "Id", "id", "ContainerID", "Container");
                if (id is null || !id.All(char.IsAsciiLetterOrDigit)) continue;
                var name = Str(o, "Name", "name", "Names") ?? id;
                if (name.Length > 128) name = name[..128];
                var cpu = Percent(Str(o, "CPUPerc", "cpu_percent", "CPU"));
                var memText = Str(o, "MemUsage", "mem_usage");
                var mem = memText is null ? null : Size(memText.Split('/')[0]);
                rows.Add(new StatsRow(id, name, cpu is { } p ? Math.Round(p / 100, 3) : null, mem));
            }
            catch (JsonException) { }
        }
        return rows;
    }

    /// <summary><c>id|nanoCpus|cpuQuota|cpuPeriod|memory</c> per line: the CPU limit in cores (null = none), the memory limit in MB.</summary>
    internal static Dictionary<string, (double? Cpu, long? Mem)> ParseInspect(string text)
    {
        var map = new Dictionary<string, (double?, long?)>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var f = raw.Trim().Split('|');
            if (f.Length < 5 || f[0].Length == 0) continue;
            long L(string v) => long.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
            var nano = L(f[1]);
            var quota = L(f[2]);
            var period = L(f[3]);
            var memory = L(f[4]);
            double? cpu = nano > 0 ? nano / 1e9 : quota > 0 && period > 0 ? (double)quota / period : null;
            map[f[0]] = (cpu is { } c ? Math.Round(c, 3) : null, memory > 0 ? memory / (1024 * 1024) : null);
        }
        return map;
    }

    private static string? Str(JsonElement o, params string[] names)
    {
        foreach (var n in names)
            if (o.TryGetProperty(n, out var v))
            {
                if (v.ValueKind == JsonValueKind.String) return v.GetString();
                if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
                if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0 && v[0].ValueKind == JsonValueKind.String) return v[0].GetString();
            }
        return null;
    }

    internal static double? Percent(string? s)
    {
        if (s is null) return null;
        s = s.Trim().TrimEnd('%');
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) && v >= 0 ? v : null;
    }

    /// <summary>"21.3MiB", "1.2GiB", "512kB", "0B" → MB.</summary>
    internal static long? Size(string s)
    {
        s = s.Trim();
        var i = 0;
        while (i < s.Length && (char.IsAsciiDigit(s[i]) || s[i] == '.')) i++;
        if (i == 0 || !double.TryParse(s[..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return null;
        var unit = s[i..].Trim().ToLowerInvariant();
        double mb = unit switch
        {
            "b" or "" => v / (1024 * 1024),
            "kib" or "kb" => v / 1024,
            "mib" or "mb" => v,
            "gib" or "gb" => v * 1024,
            "tib" or "tb" => v * 1024 * 1024,
            _ => double.NaN,
        };
        return double.IsNaN(mb) ? null : (long)Math.Round(mb);
    }

    internal static async Task<(int Exit, string Stdout)?> RunAsync(string program, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(program))
        {
            WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process? p;
        try { p = Process.Start(psi); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException) { return null; }
        if (p is null) return null;
        using (p)
        {
            try { p.StandardInput.Close(); } catch (IOException) { }
            var stdout = ReadBoundedAsync(p.StandardOutput);
            _ = p.StandardError.ReadToEndAsync(CancellationToken.None);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (Exception kx) when (kx is InvalidOperationException or Win32Exception) { }
                ct.ThrowIfCancellationRequested();
                return null;
            }
            try { return (p.ExitCode, await stdout.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is TimeoutException or IOException) { return null; }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader)
    {
        var sb = new StringBuilder();
        var buf = new char[8192];
        int n;
        while ((n = await reader.ReadAsync(buf.AsMemory()).ConfigureAwait(false)) > 0)
            if (sb.Length < MaxOutputChars) sb.Append(buf, 0, Math.Min(n, MaxOutputChars - sb.Length));
        return sb.ToString();
    }
}
