using System.Text.Json.Serialization;
using BeagleTerm.Utilities;

namespace BeagleTerm.Lifetimes;

[JsonConverter(typeof(JsonStringEnumConverter<ThingKind>))]
public enum ThingKind { Worktree, Branch, Terminal, Host, Folder }

/// <summary>Something BeagleTerm made that has to end some day.</summary>
/// <param name="Name">The full path of a worktree or folder, the name of a branch, the id of a terminal or host process.</param>
/// <param name="In">The git folder of the repository a branch is in; null for everything else.</param>
public sealed record Thing(ThingKind Kind, string Name, string? In = null)
{
    /// <summary>By its real path, as git names it: whoever comes by a link must find the same record.</summary>
    public static Thing Worktree(string path) => new(ThingKind.Worktree, RealPath(FullPath(path), links: 0));
    public static Thing Folder(string path) => new(ThingKind.Folder, FullPath(path));
    public static Thing Branch(string repository, string name) => new(ThingKind.Branch, name, FullPath(repository));
    public static Thing Terminal(string id) => new(ThingKind.Terminal, id);
    /// <summary>A process that holds terminals or a session for the server.</summary>
    public static Thing Host(string id) => new(ThingKind.Host, id);

    /// <summary>As one is compared: Windows does not tell capitals from small letters in a path.</summary>
    private string Key => $"{Kind}\n{(Kind is ThingKind.Worktree or ThingKind.Folder ? Cased(Name) : Name)}\n{(In is null ? "" : Cased(In))}";

    public bool Equals(Thing? other) => other is not null && Key == other.Key;
    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);

    /// <summary>What its record is filed under.</summary>
    internal string Id => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Key)))[..32];

    /// <summary>For a person: "the terminal 1a2b3c4d".</summary>
    public override string ToString() => Kind switch
    {
        ThingKind.Worktree => $"the worktree {Path.GetFileName(Name)}",
        ThingKind.Branch => $"the branch {Name}",
        ThingKind.Terminal => $"the terminal {Name[..Math.Min(8, Name.Length)]}",
        ThingKind.Host => $"the host {Name}",
        _ => $"the folder {Path.GetFileName(Name)}",
    };

    private static string FullPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>With every link in the part that is there followed. What can't be followed stays as it is.</summary>
    private static string RealPath(string path, int links)
    {
        if (Path.GetDirectoryName(path) is not { } parent) return path;
        var real = Path.Combine(RealPath(parent, links), Path.GetFileName(path));
        try
        {
            return links < 40 && new DirectoryInfo(real).LinkTarget is { } target ? RealPath(FullPath(Path.Combine(Path.GetDirectoryName(real)!, target)), links + 1) : real;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return real; }
    }

    private static string Cased(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
}

[JsonConverter(typeof(JsonStringEnumConverter<OwnerKind>))]
public enum OwnerKind { BacklogItem, Terminal, Session, Server, User }

/// <summary>Whose a thing is. <paramref name="Id"/> is null for the user, and for the server, which <see cref="LifetimeRecord.By"/> tells.</summary>
public sealed record LifetimeOwner(OwnerKind Kind, string? Id = null)
{
    public static LifetimeOwner Item(string id) => new(OwnerKind.BacklogItem, id);
    public static LifetimeOwner Terminal(string id) => new(OwnerKind.Terminal, id);
    public static LifetimeOwner Session(string id) => new(OwnerKind.Session, id);
    public static readonly LifetimeOwner Server = new(OwnerKind.Server);
    public static readonly LifetimeOwner User = new(OwnerKind.User);
}

[JsonConverter(typeof(JsonStringEnumConverter<EndKind>))]
public enum EndKind
{
    /// <summary>When its work is on main.</summary>
    Merged,
    /// <summary>With its owner.</summary>
    WithOwner,
    /// <summary>At a time, and not before it.</summary>
    AtTime,
    /// <summary>On purpose not with its owner.</summary>
    Outlives,
}

/// <param name="At">For <see cref="EndKind.AtTime"/>.</param>
/// <param name="Why">For <see cref="EndKind.Outlives"/>: what it goes on for, and what ends it.</param>
public sealed record LifetimeEnd(EndKind Kind, DateTimeOffset? At = null, string? Why = null)
{
    public static readonly LifetimeEnd Merged = new(EndKind.Merged);
    public static readonly LifetimeEnd WithOwner = new(EndKind.WithOwner);
    public static LifetimeEnd AtTime(DateTimeOffset at) => new(EndKind.AtTime, at);
    /// <summary>Asked for by name. What an agent makes for its work ends with that; what a person asks for stays until they remove it.</summary>
    public static LifetimeEnd AsAskedBy(bool agent) => agent ? Merged : Outlives("whoever asked for it removes it");
    public static LifetimeEnd Outlives(string why) => new(EndKind.Outlives, Why: why);
}

/// <summary>One process, also when its number is used again.</summary>
public sealed record ProcessIdentity(int Pid, long? Started)
{
    public static ProcessIdentity Of(int pid) => new(pid, LocalServerDiscovery.ProcessStartTicks(pid));
    private static readonly Lazy<ProcessIdentity> Own = new(() => Of(Environment.ProcessId));
    public static ProcessIdentity This => Own.Value;

    [JsonIgnore]
    public bool Runs => LocalServerDiscovery.IsProcessAlive(Pid, Started);
}

/// <summary>
/// Whose a thing is, what ends it and what hangs on it, written before the thing is made (docs/features/lifetimes.md), so that clearing
/// up reads instead of guessing.
/// </summary>
/// <param name="By">The server that made it.</param>
public sealed record LifetimeRecord(Thing Thing, LifetimeOwner Owner, LifetimeEnd End, DateTimeOffset Made, ProcessIdentity By)
{
    /// <summary>What it can't do without: none of these may go before it.</summary>
    public IReadOnlyList<Thing> Needs { get; init; } = [];

    /// <summary>What goes with it.</summary>
    public IReadOnlyList<Thing> With { get; init; } = [];

    /// <summary>The process it is, for a <see cref="ThingKind.Host"/> that has started.</summary>
    public ProcessIdentity? Process { get; init; }
}
