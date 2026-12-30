using System.Globalization;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.Containers;

/// <summary>
/// The real host for <see cref="ContainerIdleStop"/> on Linux (and WSL): the container runtime's own command, and
/// <c>/proc</c> and <c>/sys/fs/cgroup</c> for what a container does. Every figure of <c>/proc/&lt;pid&gt;</c> counts only
/// when that process's cgroup names the container: with a runtime in another VM or distro the pid is a stranger's here.
/// Elsewhere <see cref="Create"/> answers null: there a container's processes are out of sight, so its use can't be told.
/// </summary>
internal sealed class LinuxContainerHost : IContainerHost
{
    internal static readonly TimeSpan ActTimeout = TimeSpan.FromMinutes(3);
    private static readonly string[] ClientNames = ["docker", "docker-compose", "podman", "podman-compose"];

    private readonly HostContainerReader _reader;
    private readonly string _proc;
    private readonly string _cgroups;
    private readonly Func<IReadOnlyList<AgentProcessDetector.ProcInfo>> _processes;
    private volatile string _runtime = "docker";

    /// <summary>Test seam: how a command that changes something runs, as <see cref="HostContainerReader.Run"/> but with more time.</summary>
    internal Func<string, IReadOnlyList<string>, CancellationToken, Task<(int Exit, string Stdout)?>> Run { get; init; } =
        static (program, args, ct) => HostContainerReader.RunAsync(program, args, ActTimeout, ct);

    internal LinuxContainerHost(HostContainerReader reader, string proc, string cgroups, Func<IReadOnlyList<AgentProcessDetector.ProcInfo>> processes)
    {
        _reader = reader;
        _proc = proc;
        _cgroups = cgroups;
        _processes = processes;
    }

    public static LinuxContainerHost? Create() => OperatingSystem.IsLinux() && Directory.Exists("/proc")
        ? new LinuxContainerHost(new HostContainerReader(), "/proc", "/sys/fs/cgroup", AgentProcessDetector.SharedSnapshot)
        : null;

    public async Task<ContainerReading> ReadAsync(CancellationToken ct)
    {
        var (runtime, running) = await _reader.RunningAsync(ct).ConfigureAwait(false);
        if (runtime is not null) _runtime = runtime;
        return new ContainerReading(runtime is not null, running);
    }

    public ContainerUse Use(ContainerFacts container)
    {
        var dir = Path.Combine(_proc, container.Pid.ToString(CultureInfo.InvariantCulture));
        if (container.Pid <= 0 || CgroupOf(dir, container.Id) is not { } cgroup) return new ContainerUse(null, null);
        return new ContainerUse(Connections(dir), CpuSeconds(cgroup));
    }

    /// <summary>The container's cgroup (<c>0::/…docker-&lt;id&gt;.scope</c>), or null when this process isn't the container's.</summary>
    private static string? CgroupOf(string dir, string id) =>
        Text(Path.Combine(dir, "cgroup"))?.Split('\n').FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal) && l.Contains(id, StringComparison.Ordinal))?[3..].Trim();

    private double? CpuSeconds(string cgroup) =>
        Text(_cgroups + cgroup + "/cpu.stat")?.Split('\n').FirstOrDefault(l => l.StartsWith("usage_usec ", StringComparison.Ordinal)) is { } line
        && long.TryParse(line["usage_usec ".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var usec) ? usec / 1e6 : null;

    /// <summary>
    /// Connections to a port something in the container's network namespace listens on, so another container's count too. One with
    /// both ends in the namespace is the container talking to itself: SQL Server keeps one open for good.
    /// </summary>
    private static int? Connections(string dir)
    {
        if (Text(Path.Combine(dir, "net", "tcp")) is not { } v4) return null;
        var v6 = Path.Combine(dir, "net", "tcp6");
        var rows = v4;
        if (File.Exists(v6)) // a kernel without IPv6 has none
        {
            if (Text(v6) is not { } more) return null;
            rows += "\n" + more;
        }
        return OpenFromOutside(rows);
    }

    internal static int OpenFromOutside(string rows)
    {
        var listening = new HashSet<string>(StringComparer.Ordinal);
        var open = new List<(string Local, string Remote)>();
        foreach (var row in rows.Split('\n'))
        {
            var f = row.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 4 || !f[0].EndsWith(':')) continue;
            if (f[3] == "0A") listening.Add(Port(f[1]));
            else if (f[3] == "01") open.Add((f[1], f[2]));
        }
        var ends = open.ToHashSet();
        return open.Count(c => listening.Contains(Port(c.Local)) && !ends.Contains((c.Remote, c.Local)));

        static string Port(string address) => address[(address.LastIndexOf(':') + 1)..];
    }

    public IReadOnlyList<ContainerClient>? Clients()
    {
        var table = _processes();
        if (table.Count == 0) return null;
        return [.. table.Where(p => ClientNames.Contains(Path.GetFileName(p.Name))).Select(p => new ContainerClient([p.Name, .. p.Args], DirectoryOf(p.Pid)))];
    }

    private string DirectoryOf(int pid)
    {
        try { return new FileInfo(Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture), "cwd")).LinkTarget ?? ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    public async Task<ContainerPresence> PresenceAsync(string id, CancellationToken ct)
    {
        // A list and not an inspect: that fails alike for a container that is gone and a runtime that doesn't answer.
        if (await Run(_runtime, ["ps", "-a", "--no-trunc", "--filter", $"id={id}", "--format", "{{.State}}"], ct).ConfigureAwait(false) is not { Exit: 0 } r)
            return ContainerPresence.Unreadable;
        return r.Stdout.Trim() switch
        {
            "" => ContainerPresence.Gone,
            "exited" or "created" or "dead" or "stopped" => ContainerPresence.Stopped,
            _ => ContainerPresence.Running,
        };
    }

    public Task<string?> SetRestartAsync(string id, string policy, CancellationToken ct) => ActAsync(["update", $"--restart={policy}", id], ct);
    public Task<string?> StopAsync(string id, CancellationToken ct) => ActAsync(["stop", id], ct);
    public Task<string?> StartAsync(string id, CancellationToken ct) => ActAsync(["start", id], ct);

    private async Task<string?> ActAsync(string[] args, CancellationToken ct) =>
        await Run(_runtime, args, ct).ConfigureAwait(false) switch
        {
            null => $"{_runtime} {args[0]} gave no answer",
            { Exit: 0 } => null,
            var r => $"{_runtime} {args[0]} ended with {r.Value.Exit}",
        };

    public async Task<bool?> ReadyAsync(string id, CancellationToken ct) =>
        await Run(_runtime, ["inspect", "--type", "container", "--format", "{{.State.Status}} {{if .State.Health}}{{.State.Health.Status}}{{end}}", id], ct).ConfigureAwait(false)
            is { Exit: 0 } r && r.Stdout.Trim() is "running" or "running healthy" ? true : null;

    private static string? Text(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
