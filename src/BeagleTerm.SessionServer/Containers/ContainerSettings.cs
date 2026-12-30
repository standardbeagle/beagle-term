using System.Globalization;
using System.IO.Enumeration;
using BeagleTerm.SessionServer.Settings;

namespace BeagleTerm.SessionServer.Containers;

/// <summary>One line of <c>containers.kdl</c> that names containers.</summary>
/// <param name="Repos">A live run of one of these repositories counts as use, also while it isn't connected.</param>
/// <param name="QuietCores">Processor time up to this counts as quiet, for a server that is never quite still; null: the default.</param>
/// <param name="Reason">Why it stays up (<see cref="ContainerEntryKind.Keep"/> only).</param>
internal sealed record ContainerEntry(ContainerEntryKind Kind, string Name, IReadOnlyList<string> Repos, double? QuietCores = null, string? Reason = null)
{
    public bool Names(string name) => FileSystemName.MatchesSimpleExpression(Name, name, ignoreCase: false);
}

internal enum ContainerEntryKind { Project, Container, Keep }

/// <summary>
/// Which containers of this host may be stopped when nobody uses them, from <c>containers.kdl</c> in the data folder
/// (docs/features/container-idle-stop.md). A changed file counts at once (<see cref="SettingsFile{T}"/>); without one only a
/// container whose own label says who it is for is judged.
/// </summary>
internal sealed record ContainerSettings
{
    internal const string FileName = "containers.kdl";
    internal const int MaxEntries = 500;
    internal const int LeastIdleMinutes = 5, MostIdleMinutes = 7 * 24 * 60;

    /// <summary>The label with which a container says who it is for.</summary>
    internal const string OwnerLabel = "beagleterm.owner";
    /// <summary>The label with which a container says which repositories' runs use it, now and then too: names, with commas.</summary>
    internal const string UsedByLabel = "beagleterm.used-by";
    /// <summary>The label with which a container says that it stays up, and why.</summary>
    internal const string KeepLabel = "beagleterm.keep";

    public IReadOnlyList<ContainerEntry> Entries { get; init; } = [];

    /// <summary>Also judge each container a plain <c>docker run</c> made: no compose project, no restart policy, named by no line.</summary>
    public bool OneOffs { get; init; }

    /// <summary>Other labels that say who a container is for, beside <see cref="OwnerLabel"/> and <see cref="UsedByLabel"/>.</summary>
    public IReadOnlyList<string> OwnerLabels { get; init; } = [OwnerLabel, UsedByLabel];

    public TimeSpan IdleFor { get; init; } = TimeSpan.FromMinutes(30);

    // A record compares lists by reference; the settings file asks whether the values are others.
    public bool Equals(ContainerSettings? other) => other is not null && ToString() == other.ToString();
    public override int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);

    public override string ToString() =>
        string.Join("; ", Entries.Select(e => $"{e.Kind} {e.Name} {string.Join(',', e.Repos)} {e.QuietCores?.ToString(CultureInfo.InvariantCulture)} {e.Reason}")
            .Append($"one-off {OneOffs}").Append($"owner-label {string.Join(',', OwnerLabels)}").Append($"idle-minutes {IdleFor.TotalMinutes}"));

    /// <summary>A file with a mistake at the start judges nothing: what it meant to keep is not known.</summary>
    internal static SettingsFile<ContainerSettings> In(string directory, Action<string> log) =>
        new(Path.Combine(directory, FileName), () => new ContainerSettings(), Set, log, s => s with { OwnerLabels = [] });

    internal static ContainerSettings Set(ContainerSettings settings, string name, string? value)
    {
        var words = (value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return name switch
        {
            "project" => Add(Entry(ContainerEntryKind.Project)),
            "container" => Add(Entry(ContainerEntryKind.Container)),
            "keep" when words.Length >= 2 && words[0].IndexOfAny(['*', '?']) < 0 =>
                Add(new ContainerEntry(ContainerEntryKind.Keep, words[0], [], Reason: string.Join(' ', words[1..]))),
            "keep" => throw new FormatException("keep takes a container's or a project's whole name, and why it stays up"),
            "one-off" => settings with
            {
                OneOffs = value switch { "on" => true, "off" => false, _ => throw new FormatException("one-off is on or off") },
            },
            "owner-label" => words.Length == 1 ? settings with { OwnerLabels = [.. settings.OwnerLabels, words[0]] } : throw new FormatException("owner-label takes one label"),
            "idle-minutes" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes is >= LeastIdleMinutes and <= MostIdleMinutes
                ? settings with { IdleFor = TimeSpan.FromMinutes(minutes) }
                : throw new FormatException($"idle-minutes is a number from {LeastIdleMinutes} to {MostIdleMinutes}"),
            // Elsewhere a name that isn't known changes nothing. Here it may be a misspelt keep.
            _ => throw new FormatException($"{name} is no setting of this file"),
        };

        ContainerSettings Add(ContainerEntry entry) => settings.Entries.Count < MaxEntries
            ? settings with { Entries = [.. settings.Entries, entry] }
            : throw new FormatException($"at most {MaxEntries} containers can be named");

        ContainerEntry Entry(ContainerEntryKind kind)
        {
            if (words.Length == 0) throw new FormatException($"{name} takes a name");
            var entry = new ContainerEntry(kind, words[0], []);
            foreach (var word in words[1..])
                entry = word.Split('=', 2) switch
                {
                    ["repo", { Length: > 0 } repo] => entry with { Repos = [.. entry.Repos, repo] },
                    ["cpu", var cores] when double.TryParse(cores, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var c) && c <= 64 => entry with { QuietCores = c },
                    _ => throw new FormatException($"after its name a {name} takes repo=<repository> and cpu=<cores>, not {word}"),
                };
            return entry;
        }
    }
}
