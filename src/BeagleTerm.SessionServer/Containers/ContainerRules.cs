using System.Globalization;

namespace BeagleTerm.SessionServer.Containers;

/// <summary>What the runtime says about one running container.</summary>
/// <param name="NamedVolumes">The volumes somebody gave a name: data meant to outlive the container.</param>
/// <param name="Attached">A <c>docker run</c> was attached to it when it was made.</param>
internal sealed record ContainerFacts(string Id, string Name, int Pid, DateTimeOffset? StartedAt, IReadOnlyDictionary<string, string> Labels,
    string Restart, bool HostNetwork, bool Attached, IReadOnlyList<string> NamedVolumes)
{
    public string? Project => Label("com.docker.compose.project");
    public string? ProjectDirectory => Label("com.docker.compose.project.working_dir");
    public string? Label(string name) => Labels.TryGetValue(name, out var v) && v.Length > 0 ? v : null;
}

/// <summary>A live run or booking on this host. What supplies them is no concern of the rules (<see cref="ContainerIdleStop.LiveRuns"/>).</summary>
/// <param name="OwnerPid">The process it lives with, when known.</param>
internal sealed record LiveRun(string Id, IReadOnlyDictionary<string, string> Labels, int? OwnerPid = null);

/// <summary>A container command that runs on this host (<c>docker exec</c>, <c>logs -f</c>, <c>compose</c>).</summary>
internal sealed record ContainerClient(IReadOnlyList<string> Args, string Directory);

/// <summary>What the host says about one container's use.</summary>
/// <param name="Connections">Connections from outside to a port it listens on; null: they could not be read.</param>
/// <param name="CpuSeconds">The processor time it has used since it started; null: it could not be read.</param>
internal sealed record ContainerUse(int? Connections, double? CpuSeconds);

/// <summary>Everything one look found. A null list could not be read, which is not the same as empty.</summary>
internal sealed record ContainerSurroundings(DateTimeOffset At, IReadOnlyList<LiveRun>? Runs, IReadOnlyList<ContainerClient>? Clients,
    Func<ContainerFacts, ContainerUse> Use);

internal enum ContainerVerdictKind
{
    /// <summary>Nothing uses it.</summary>
    Quiet,
    /// <summary>Something uses it, and <see cref="ContainerVerdict.Why"/> says what.</summary>
    Used,
    /// <summary>Whether it is used can't be told yet: the next look can.</summary>
    TooEarly,
    /// <summary>Whether it is used can't be told, and another look won't help. It counts as used, and is a fault of ours to put right.</summary>
    Unproven,
}

internal sealed record ContainerVerdict(ContainerVerdictKind Kind, string Why);

/// <summary>Containers that are judged, stopped and started together: those of a compose project, or one alone.</summary>
/// <param name="Key"><c>project:name</c> or <c>container:name</c>.</param>
/// <param name="OneOff">Only <c>one-off "on"</c> names it.</param>
/// <param name="Stays">Why it is never stopped; null when it may be.</param>
/// <param name="Unproven">It stays only because its own labels don't settle whom it is for, or what it holds.</param>
internal sealed record ContainerGroup(string Key, IReadOnlyList<ContainerFacts> Members, IReadOnlyList<string> Repos,
    double QuietCores = ContainerRules.QuietCores, bool OneOff = false, string? Stays = null, bool Unproven = false)
{
    public string Name => Key[(Key.IndexOf(':') + 1)..];
}

/// <summary>
/// Which containers may be stopped, and whether one is in use (docs/features/container-idle-stop.md). Pure: what was read comes
/// in, the reason goes out. The rule under all others is that what can't be told counts as in use.
/// </summary>
internal static class ContainerRules
{
    /// <summary>Of one core, on average between two looks. A job without connections shows here.</summary>
    internal const double QuietCores = 0.02;

    /// <summary>A shorter time between two readings of the processor time says nothing.</summary>
    internal static readonly TimeSpan ShortestCpuSpan = TimeSpan.FromSeconds(30);

    /// <summary>The label a run puts on the containers it started itself.</summary>
    internal const string RunLabel = "tman.run";

    /// <summary>The label with which a run says which container or compose project it uses.</summary>
    internal const string UsesLabel = "container";

    internal const string NotNamed = "no setting names it and no label of its own says who it is for";

    internal static IReadOnlyList<ContainerGroup> Groups(IReadOnlyList<ContainerFacts> running, ContainerSettings settings)
    {
        var groups = new List<ContainerGroup>();
        var kept = running.Select(c => (Container: c, Why: KeptBecause(c, settings))).ToLookup(c => c.Why is not null);
        groups.AddRange(kept[true].Select(k => new ContainerGroup($"container:{k.Container.Name}", [k.Container], [], Stays: k.Why)));
        var rest = kept[false].Select(k => k.Container).ToList();
        foreach (var project in rest.Where(c => c.Project is not null).GroupBy(c => c.Project!, StringComparer.Ordinal))
        {
            var members = project.ToList();
            var named = settings.Entries.FirstOrDefault(e => e.Kind == ContainerEntryKind.Project && e.Names(project.Key));
            if (named is not null) { groups.Add(Of($"project:{project.Key}", members, named)); continue; }
            // A line may name one container of a project; the others stay what they are.
            var alone = members.Where(c => Naming(c, settings) is not null).ToList();
            groups.AddRange(alone.Select(c => Of($"container:{c.Name}", [c], Naming(c, settings)!)));
            var others = members.Except(alone).ToList();
            if (others.Count == 0) continue;
            var owned = others.Count(c => Owned(c, settings));
            var group = Of($"project:{project.Key}", others, null);
            groups.Add(owned == 0 ? group with { Stays = NotNamed }
                : owned < others.Count || alone.Count > 0 ? group with { Stays = "only some containers of its project say who they are for", Unproven = true }
                : group);
        }
        foreach (var c in rest.Where(c => c.Project is null))
        {
            var group = Of($"container:{c.Name}", [c], Naming(c, settings));
            if (Naming(c, settings) is not null || Owned(c, settings)) groups.Add(group);
            else if (!settings.OneOffs || c.Restart != "no") groups.Add(group with { Stays = NotNamed });
            else if (c.NamedVolumes.Count > 0)
                groups.Add(group with { Stays = $"it keeps data in the volume {c.NamedVolumes[0]}, and no setting names it", Unproven = true });
            else groups.Add(group with { OneOff = true });
        }
        return [.. groups.OrderBy(g => g.Key, StringComparer.Ordinal)];
    }

    private static ContainerEntry? Naming(ContainerFacts c, ContainerSettings settings) =>
        settings.Entries.FirstOrDefault(e => e.Kind == ContainerEntryKind.Container && e.Names(c.Name));

    private static bool Owned(ContainerFacts c, ContainerSettings settings) => settings.OwnerLabels.Any(l => c.Label(l) is not null);

    private static string? KeptBecause(ContainerFacts c, ContainerSettings settings) =>
        settings.Entries.FirstOrDefault(e => e.Kind == ContainerEntryKind.Keep && (e.Name == c.Name || e.Name == c.Project)) is { } keep
            ? $"it is to stay up: {keep.Reason}"
            : c.Label(ContainerSettings.KeepLabel) is { } why ? $"it is to stay up: {why}" : null;

    private static ContainerGroup Of(string key, IReadOnlyList<ContainerFacts> members, ContainerEntry? entry) =>
        new(key, members,
            [.. (entry?.Repos ?? []).Concat(members.SelectMany(m => (m.Label(ContainerSettings.UsedByLabel) ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))).Distinct(StringComparer.Ordinal)],
            entry?.QuietCores ?? QuietCores);

    /// <summary>Whether a run says that it uses the container or project, or it is the run that started it.</summary>
    internal static bool Uses(LiveRun run, string name, IEnumerable<int> mainPids) =>
        run.Labels.TryGetValue(UsesLabel, out var used) && used == name
        // A booking that lives with the container's own process only counts what it takes: every container has one where they are booked.
        && !(run.OwnerPid is { } owner && mainPids.Contains(owner));

    /// <param name="cpuBefore">The processor time of the group at an earlier look, or null at the first.</param>
    /// <param name="cpu">What this look read of it; null when it couldn't.</param>
    internal static ContainerVerdict Judge(ContainerGroup group, ContainerSurroundings around, TimeSpan idleFor,
        (double Seconds, DateTimeOffset At)? cpuBefore, out double? cpu)
    {
        cpu = null;
        var uses = group.Members.Select(m => (Container: m, Use: around.Use(m))).ToList();
        if (uses.All(u => u.Use.CpuSeconds is not null)) cpu = uses.Sum(u => u.Use.CpuSeconds!.Value);

        // On the host's network every connection of the machine is in view, so none says whether this one is used.
        var connected = uses.Where(u => !u.Container.HostNetwork).ToList();
        if (connected.Sum(u => u.Use.Connections ?? 0) is > 0 and var n) return Used($"{n} open connection{(n == 1 ? "" : "s")}");

        if (around.Runs is { } runs)
        {
            var pids = group.Members.Select(m => m.Pid).ToList();
            var names = group.Members.Select(m => m.Name).Append(group.Name).Distinct(StringComparer.Ordinal).ToList();
            if (runs.FirstOrDefault(r => group.Members.Any(m => m.Label(RunLabel) == r.Id)) is { } own) return Used($"the run {own.Id} that started it is live");
            if (runs.FirstOrDefault(r => names.Any(name => Uses(r, name, pids))) is { } user) return Used($"the run {user.Id} says that it uses it");
            if (group.Repos.FirstOrDefault(repo => runs.Any(r => OfRepo(r, repo))) is { } live) return Used($"a run of {live} is live");
        }
        if (around.Clients?.FirstOrDefault(c => Names(c, group)) is { } client) return Used($"a {Path.GetFileName(client.Args[0])} command uses it");
        if (group.OneOff && group.Members[0].Attached && around.Clients?.Any(c => c.Args.Contains("run")) == true)
            return Used("a docker run is attached");
        // Use, so the idle time begins after it: what somebody started is left alone for twice that long.
        if (group.Members.Any(m => m.StartedAt is { } at && at > around.At - idleFor)) return Used("it started a short while ago");

        // Nothing says it is used. Now what could not be read counts.
        if (connected.Any(u => u.Use.Connections is null)) return Unproven("its connections can't be read");
        if (!group.OneOff && connected.Count < uses.Count) return Unproven("it is on the host's network, where its connections can't be told from others");
        if (around.Runs is null && (group.Repos.Count > 0 || group.Members.Any(m => m.Label(RunLabel) is not null))) return Unproven("the live runs can't be read");
        if (around.Clients is null) return Unproven("the host's processes can't be read");
        if (group.Members.Any(m => m.StartedAt is null)) return Unproven("when it started can't be read");
        if (cpu is not { } now) return Unproven("its processor time can't be read");
        if (cpuBefore is not { } before || now < before.Seconds || around.At - before.At < ShortestCpuSpan)
            return new(ContainerVerdictKind.TooEarly, "its processor time was read only once");
        var cores = (now - before.Seconds) / (around.At - before.At).TotalSeconds;
        return cores > group.QuietCores ? Used($"it uses {cores.ToString("0.00", CultureInfo.InvariantCulture)} cores") : new(ContainerVerdictKind.Quiet, "nothing uses it");

        static ContainerVerdict Used(string why) => new(ContainerVerdictKind.Used, why);
        static ContainerVerdict Unproven(string why) => new(ContainerVerdictKind.Unproven, why);
    }

    /// <summary>A run may name its repository with its owner (<c>owner/name</c>) where the setting has the bare name; never the other way round.</summary>
    private static bool OfRepo(LiveRun run, string repo) =>
        run.Labels.TryGetValue("repo", out var of) && (of == repo || of[(of.LastIndexOf('/') + 1)..] == repo);

    private static bool Names(ContainerClient client, ContainerGroup group)
    {
        if (group.Members.Any(m => client.Args.Contains(m.Name))) return true;
        if (!client.Args.Contains("compose") && Path.GetFileName(client.Args[0]) != "docker-compose") return false;
        return group.Members.Any(m => m.Project is { } p && (client.Args.Contains(p) || client.Args.Contains($"--project-name={p}"))
            || m.ProjectDirectory is { } dir && dir == client.Directory);
    }
}
