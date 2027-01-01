using BeagleTerm.SessionServer.Settings;

namespace BeagleTerm.SessionServer.CommandPolicy;

/// <summary>What is done with a command Claude asks about.</summary>
/// <param name="Verdict">The one word on the wire: <c>off</c>, <c>allow</c>, <c>ask</c> or <c>refuse</c>.</param>
/// <param name="Message">For the agent, with a refusal.</param>
internal sealed record CommandJudgement(string Verdict, string? Message = null);

/// <summary>
/// Command approval on this host, from <c>command-policy.kdl</c> in the data folder (docs/features/command-approval.md):
/// <c>approve "on"</c>, and a <c>block "…"</c> for each entry of the user's own. Without the file it is off.
/// </summary>
internal sealed record CommandPolicySettings
{
    internal const string FileName = "command-policy.kdl";
    internal const string ApproveName = "approve", BlockName = "block";
    internal const int MaxOwn = 200;

    public bool On { get; init; }
    public IReadOnlyList<OwnBlock> Own { get; init; } = [];

    // A record compares lists by reference; the settings file asks whether the values are others.
    public bool Equals(CommandPolicySettings? other) => other is not null && On == other.On && Own.Select(o => o.Line).SequenceEqual(other.Own.Select(o => o.Line));
    public override int GetHashCode() => HashCode.Combine(On, Own.Count);
    // For the log: an entry's text stays out of it.
    public override string ToString() => $"command approval {(On ? "on" : "off")}, {Own.Count} entries of the user's own";

    internal static SettingsFile<CommandPolicySettings> In(string directory, Action<string> log) =>
        new(Path.Combine(directory, FileName), () => new CommandPolicySettings(), Set, log);

    private static CommandPolicySettings Set(CommandPolicySettings settings, string name, string? value) => name switch
    {
        ApproveName => settings with { On = value switch { "on" => true, "off" => false, _ => throw new FormatException($"{ApproveName} is \"on\" or \"off\"") } },
        BlockName when settings.Own.Count >= MaxOwn => throw new FormatException($"at most {MaxOwn} entries can be made"),
        BlockName => settings with { Own = [.. settings.Own, OwnBlock.Parse(value ?? "")] },
        // Elsewhere a name that isn't known changes nothing. Here it may be a misspelt block.
        _ => throw new FormatException($"{name} is no setting of this file"),
    };

    public CommandJudgement Judge(string command)
    {
        if (!On) return new("off");
        if (CommandParts.Of(command) is not { } parts) return new("ask");
        var blocks = Own.Select(o => o.ToBlock()).Concat(CommandBlocklist.BuiltIn).ToList();
        var met = blocks.Where(b => parts.Any(b.Covers)).ToList();
        var advised = met.Where(b => b.Advice is not null).ToList();
        if (advised.Count > 0)
            return new("refuse", "BeagleTerm's command approval refused this, not the user; nothing ran. "
                + string.Join(" ", advised.Select(b => $"On its blocklist: {b.What}. Instead: {b.Advice}")));
        return new(met.Count > 0 ? "ask" : "allow");
    }
}
