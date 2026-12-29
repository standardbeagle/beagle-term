using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// <c>backlog.fit {project, agent?}</c>: how well a host could take one more agent for a project now. Each daemon judges itself;
/// <see cref="BacklogFitRule"/> compares the answers where all hosts are seen.
/// </summary>
/// <param name="Refusal">Why it can't be started there (<see cref="BacklogFitRefusals"/>); null when it can.</param>
/// <param name="HasPlace">Whether another agent may start now, as far as the running cap and the machine's capacity say.</param>
/// <param name="Load">How busy the host is, 0 to 1: the fullest of its processor and its memory. Null when it could not be measured.</param>
/// <param name="Text">The same in words.</param>
/// <param name="IsFree">
/// Whether it would soon get to an item that no host was chosen for: it has a place, and few items of its own are due before it. Null: an older
/// session server, which does not keep such items apart.
/// </param>
/// <param name="TakesFiles">Whether an item's attached files can go there with it. Null: an older session server, which would drop them, or a refusal.</param>
public sealed record BacklogFit(
    [property: JsonPropertyName("refusal")] string? Refusal,
    [property: JsonPropertyName("hasPlace")] bool HasPlace,
    [property: JsonPropertyName("load")] double? Load,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("isFree")] bool? IsFree = null,
    [property: JsonPropertyName("takesFiles")] bool? TakesFiles = null);

public static class BacklogFitRefusals
{
    public const string NoProject = "no-project", NoAgent = "no-agent", Paused = "paused";
}

public static class BacklogFitRule
{
    /// <summary>Loads closer than this are the same: a suggestion must not change with every reading.</summary>
    public const double SameLoad = 0.1;

    /// <summary>
    /// The host to suggest, or null when none can take it: one with a place before one where it would wait, then the least loaded,
    /// a measured one before one that is not. <paramref name="preferred"/> (the host already chosen) stays unless another is
    /// clearly better; other ties go to the first by key, so that every window suggests the same.
    /// </summary>
    public static string? Best(IEnumerable<(string HostKey, BacklogFit Fit)> hosts, string? preferred)
    {
        var fits = hosts.Where(h => h.Fit.Refusal is null).ToList();
        if (fits.Any(h => h.Fit.HasPlace)) fits.RemoveAll(h => !h.Fit.HasPlace);
        if (fits.Any(h => h.Fit.Load is not null)) fits.RemoveAll(h => h.Fit.Load is null);
        if (fits.Count == 0) return null;
        var least = fits.Min(h => h.Fit.Load ?? 0);
        return fits.Where(h => (h.Fit.Load ?? 0) - least < SameLoad)
            .OrderByDescending(h => h.HostKey == preferred).ThenBy(h => h.HostKey, StringComparer.Ordinal).First().HostKey;
    }
}
