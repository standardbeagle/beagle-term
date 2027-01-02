using System.Globalization;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Settings;

namespace BeagleTerm.SessionServer.Proof;

/// <summary>What becomes of the videos of accepted work.</summary>
/// <param name="Days">Deleted once they are this old; null: not by age.</param>
/// <param name="WhenFull">The oldest go when a new file needs the room.</param>
internal sealed record OldVideos(int? Days = null, bool WhenFull = false);

/// <summary>
/// What proof this computer wants of finished work, from <c>proof.kdl</c> in the data folder (docs/features/proof.md). A changed file counts at
/// once (<see cref="SettingsFile{T}"/>), for the agents that start after it: what one is held to is what it was told.
/// </summary>
internal sealed record ProofSettings
{
    internal const string FileName = "proof.kdl";
    internal const int MaxProjects = 500, MaxPrivate = 500;

    public IReadOnlyDictionary<string, ProofWish> Wishes { get; init; } = new Dictionary<string, ProofWish>(StringComparer.Ordinal)
    {
        [ProofKinds.Video] = ProofWish.WhenItApplies, [ProofKinds.Presentation] = ProofWish.Always,
        [ProofKinds.Report] = ProofWish.Always, [ProofKinds.PressRelease] = ProofWish.WhenItApplies,
    };
    /// <summary>What a project wants otherwise, by its key.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, ProofWish>> Projects { get; init; } =
        new Dictionary<string, IReadOnlyDictionary<string, ProofWish>>(StringComparer.Ordinal);
    /// <summary>Names of clients, computers and people that are taken out of every text that is handed in.</summary>
    public IReadOnlyList<string> Private { get; init; } = [];
    public int TaskMegabytes { get; init; } = 300;
    public int HostGigabytes { get; init; } = 20;
    public OldVideos OldVideos { get; init; } = new();
    /// <summary>Who writes the texts made from proof, and who reads them after.</summary>
    public ProofModelName Writer { get; init; } = new(ProofModelName.Agy, "gemini-4-neon-high");
    public ProofModelName Reviewer { get; init; } = new(ProofModelName.Codex, "gpt-6.3-astra");

    // A record compares collections by reference; the settings file asks whether the values are others.
    public bool Equals(ProofSettings? other) => other is not null && ToString() == other.ToString();
    public override int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);
    public override string ToString() => string.Join("; ", [WishText(Wishes), .. Projects.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {WishText(p.Value)}"),
        $"{Private.Count} private names {string.Join(',', Private).GetHashCode(StringComparison.Ordinal)}", $"{TaskMegabytes} MB a task, {HostGigabytes} GB in all", $"{OldVideos}", $"{Writer} writes, {Reviewer} reviews"]);

    internal static SettingsFile<ProofSettings> In(string directory, Action<string> log) =>
        new(Path.Combine(directory, FileName), () => new ProofSettings(), Set, log);

    /// <summary>What a task's agent is asked for: the task's own wishes over its project's, and those over this computer's.</summary>
    /// <param name="own">What was chosen as the task was queued (<see cref="BacklogItem.Proof"/>).</param>
    internal IReadOnlyList<ProofAsk> AsksOf(string project, IReadOnlyDictionary<string, ProofWish>? own = null) => [.. ProofKinds.All
        .Select(kind => (kind, wish: own?.TryGetValue(kind, out var its) == true ? its
            : Projects.GetValueOrDefault(project)?.TryGetValue(kind, out var theirs) == true ? theirs : Wishes[kind]))
        .Where(k => k.wish != ProofWish.Never).Select(k => new ProofAsk(k.kind, k.wish == ProofWish.WhenItApplies))];

    internal static string Word(ProofWish wish) => wish switch { ProofWish.Always => "always", ProofWish.Never => "never", _ => "when-it-applies" };

    internal static ProofWish? WishOf(string? word) => word switch
    {
        "always" => ProofWish.Always, "never" => ProofWish.Never, "when-it-applies" => ProofWish.WhenItApplies, _ => null,
    };

    /// <summary><c>video=never,report=always</c>; a <see cref="FormatException"/> says what can be written.</summary>
    internal static IReadOnlyDictionary<string, ProofWish> ParseWishes(string text)
    {
        var wishes = new Dictionary<string, ProofWish>(StringComparer.Ordinal);
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Split('=') is not [var kind, var word] || !ProofKinds.All.Contains(kind) || WishOf(word) is not { } wish)
                throw new FormatException($"what is wanted is written as video=never,report=always: of {string.Join(", ", ProofKinds.All)}, each always, when-it-applies or never");
            wishes[kind] = wish;
        }
        return wishes;
    }

    internal static string WishText(IReadOnlyDictionary<string, ProofWish> wishes) =>
        string.Join(',', ProofKinds.All.Where(wishes.ContainsKey).Select(k => $"{k}={Word(wishes[k])}"));

    /// <summary>Each kind and its word, for the wire.</summary>
    internal static IReadOnlyDictionary<string, string> Words(IReadOnlyDictionary<string, ProofWish> wishes) =>
        ProofKinds.All.Where(wishes.ContainsKey).ToDictionary(k => k, k => Word(wishes[k]), StringComparer.Ordinal);

    internal string OldVideosWord => OldVideos.Days is { } days ? days.ToString(CultureInfo.InvariantCulture) : OldVideos.WhenFull ? "when-full" : "keep";

    /// <summary>The lines of the file that say what each project wants otherwise, with one project's wishes changed; none: it has the computer's.</summary>
    internal IReadOnlyList<string> ProjectLines(string key, IReadOnlyDictionary<string, ProofWish> wishes) =>
        [.. Projects.Where(p => p.Key != key).Append(new(key, wishes)).Where(p => p.Value.Count > 0).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{WishText(p.Value)} {p.Key}")];

    /// <summary>A project has another key. What the new one wants already stays. The problem, or null.</summary>
    internal static string? MoveProject(SettingsFile<ProofSettings> file, string from, string to)
    {
        // Twice, as before every change of the list: what somebody wrote into the file just now counts once two looks found it.
        file.Look();
        file.Look();
        var now = file.Now;
        if (!now.Projects.TryGetValue(from, out var wishes)) return null;
        var rest = now with { Projects = now.Projects.Where(p => p.Key != from).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) };
        return file.Write([], ("project", rest.ProjectLines(to, rest.Projects.GetValueOrDefault(to) ?? wishes)));
    }

    internal static ProofSettings Set(ProofSettings s, string name, string? value)
    {
        return name switch
        {
            _ when ProofKinds.All.Contains(name) => s with
            {
                Wishes = new Dictionary<string, ProofWish>(s.Wishes, StringComparer.Ordinal)
                { [name] = WishOf(value) ?? throw new FormatException($"{name} is always, when-it-applies or never") },
            },
            "project" => value?.Split(' ', 2, StringSplitOptions.TrimEntries) is [var wishes, { Length: > 0 } key] && s.Projects.Count < MaxProjects
                ? s with { Projects = new Dictionary<string, IReadOnlyDictionary<string, ProofWish>>(s.Projects, StringComparer.Ordinal) { [key] = ParseWishes(wishes) } }
                : throw new FormatException($"project takes what it wants and then its key, such as  project \"video=never git:example.com/app\", at most {MaxProjects} times"),
            "private" => value is { Length: >= 3 and <= 200 } && s.Private.Count < MaxPrivate ? s with { Private = [.. s.Private, value] }
                : throw new FormatException($"private takes one name of 3 to 200 characters, at most {MaxPrivate} times"),
            "writer" => s with { Writer = ProofModelName.Parse(value) },
            "reviewer" => s with { Reviewer = ProofModelName.Parse(value) },
            "task-mb" => s with { TaskMegabytes = Number(10, 10_000) },
            "host-gb" => s with { HostGigabytes = Number(1, 10_000) },
            "old-videos" => s with
            {
                OldVideos = value switch { "keep" => new(), "when-full" => new(WhenFull: true), _ => new(Days: Number(1, 3650, " days, keep or when-full")) },
            },
            _ => s,
        };

        int Number(int least, int most, string or = "") =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= least && n <= most ? n
                : throw new FormatException($"{name} is a number from {least} to {most}{or}");
    }
}
