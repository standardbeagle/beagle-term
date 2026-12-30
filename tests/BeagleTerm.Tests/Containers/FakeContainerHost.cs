using BeagleTerm.SessionServer.Containers;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Tests.Containers;

/// <summary>One container of a <see cref="FakeContainerHost"/>, and what its use looks like.</summary>
internal sealed class FakeContainer(string name, DateTimeOffset startedAt)
{
    public string Name => name;
    public string Id { get; } = $"id-{name}";
    public int Pid { get; set; } = 1000;
    public DateTimeOffset? StartedAt { get; set; } = startedAt;
    public Dictionary<string, string> Labels { get; } = [];
    public string Restart { get; set; } = "no";
    public bool HostNetwork { get; set; }
    public bool Attached { get; set; }
    public List<string> Volumes { get; } = [];
    public bool Running { get; set; } = true;
    public bool Removed { get; set; }
    public int? Connections { get; set; } = 0;
    public double? Cpu { get; set; } = 10;
    public bool Refuses { get; set; }

    public ContainerFacts Facts => new(Id, Name, Pid, StartedAt, Labels, Restart, HostNetwork, Attached, Volumes);
}

/// <summary>A container runtime in memory. It can't remove a container: the duty has no way to ask for it.</summary>
internal sealed class FakeContainerHost(FakeTimeProvider time) : IContainerHost
{
    public List<FakeContainer> All { get; } = [];
    public List<string> Acts { get; } = [];
    public bool Unreadable { get; set; }
    public List<ContainerClient>? Commands { get; set; } = [];
    public Action<string>? BeforeAct { get; set; }

    /// <summary>A container that has run for a day.</summary>
    public FakeContainer Add(string name, string? project = null)
    {
        var c = new FakeContainer(name, time.GetUtcNow().AddDays(-1));
        if (project is not null) c.Labels["com.docker.compose.project"] = project;
        All.Add(c);
        return c;
    }

    public FakeContainer this[string name] => All.Single(c => c.Name == name);

    public Task<ContainerReading> ReadAsync(CancellationToken ct) =>
        Task.FromResult(new ContainerReading(true, Unreadable ? null : [.. All.Where(c => c is { Running: true, Removed: false }).Select(c => c.Facts)]));

    public ContainerUse Use(ContainerFacts container) => new(this[container.Name].Connections, this[container.Name].Cpu);
    public IReadOnlyList<ContainerClient>? Clients() => Commands;

    public Task<ContainerPresence> PresenceAsync(string id, CancellationToken ct) => Task.FromResult(
        Unreadable ? ContainerPresence.Unreadable : All.SingleOrDefault(c => c.Id == id) switch
        {
            null or { Removed: true } => ContainerPresence.Gone,
            { Running: true } => ContainerPresence.Running,
            _ => ContainerPresence.Stopped,
        });

    public Task<string?> SetRestartAsync(string id, string policy, CancellationToken ct) => Act(id, $"restart={policy}", c => c.Restart = policy);
    public Task<string?> StopAsync(string id, CancellationToken ct) => Act(id, "stop", c => c.Running = false);
    public Task<string?> StartAsync(string id, CancellationToken ct) => Act(id, "start", c =>
    {
        if (!c.Running) c.StartedAt = time.GetUtcNow();
        c.Running = true;
    });

    private Task<string?> Act(string id, string what, Action<FakeContainer> act)
    {
        var c = All.Single(c => c.Id == id);
        BeforeAct?.Invoke($"{what} {c.Name}");
        if (c.Refuses) return Task.FromResult<string?>("docker stop ended with 1");
        Acts.Add($"{what} {c.Name}");
        act(c);
        return Task.FromResult<string?>(null);
    }

    public Task<bool?> ReadyAsync(string id, CancellationToken ct) => Task.FromResult<bool?>(All.Single(c => c.Id == id).Running ? true : null);
}
