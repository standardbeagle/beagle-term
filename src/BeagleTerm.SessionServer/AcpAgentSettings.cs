using BeagleTerm.Acp;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The models and efforts an ACP agent said it takes when it last started on this host (its <c>configOptions</c>). An agent tells
/// them only once it runs, so before its first chat here they are <see cref="Unknown"/>.
/// </summary>
internal sealed record AcpAgentSettings(IReadOnlyList<string> Models, IReadOnlyList<string> Efforts)
{
    internal const string ModelCategory = "model", EffortCategory = "thought_level";
    /// <summary>One agent lists some hundred models.</summary>
    internal const int MaxValues = 500, MaxValueChars = 128;

    public static readonly AcpAgentSettings Unknown = new([], []);

    public static AcpAgentSettings From(IReadOnlyList<AcpConfigOption>? options) => new(ValuesOf(options, ModelCategory), ValuesOf(options, EffortCategory));

    /// <summary>The agent's setting of a category, by the id it is changed through; null when it has none.</summary>
    public static string? IdOf(IReadOnlyList<AcpConfigOption>? options, string category) => options?.FirstOrDefault(o => o.Category == category)?.Id;

    private static string[] ValuesOf(IReadOnlyList<AcpConfigOption>? options, string category) =>
        [.. (options?.FirstOrDefault(o => o.Category == category)?.Options ?? []).Select(c => c.Value)
            .Where(v => v is { Length: > 0 and <= MaxValueChars } && !v.Any(char.IsControl)).Distinct(StringComparer.Ordinal).Take(MaxValues)];
}
