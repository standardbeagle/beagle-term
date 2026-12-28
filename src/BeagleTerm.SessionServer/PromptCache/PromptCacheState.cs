namespace BeagleTerm.SessionServer.PromptCache;

/// <summary>What is known of an agent's last model reply. What nobody reported is null, never guessed.</summary>
/// <param name="RepliedAt">When the model last replied. Not the terminal's last output, which a spinner or a resize also makes.</param>
/// <param name="ContextTokens">What the next message sends again: the last reply's input, cache reads and cache writes.</param>
/// <param name="Lifetime">How long the provider keeps the cache, when the agent's own usage says.</param>
/// <param name="LongestLifetime">The longest the provider keeps one: past it the cache has probably lapsed, whatever its lifetime was.</param>
internal sealed record PromptCacheFacts(DateTime RepliedAt, long? ContextTokens, TimeSpan? Lifetime, TimeSpan LongestLifetime);

/// <summary>Where an agent's prompt cache stands at one moment (docs/features/prompt-cache-warning.md).</summary>
/// <param name="WarmUntil">When the cache lapses; null when its lifetime is not known.</param>
/// <param name="Warns">Whether answering now costs enough to say so.</param>
internal sealed record PromptCacheStatus(string State, DateTime RepliedAt, DateTime? WarmUntil, long? ContextTokens, bool Warns)
{
    public const string Warm = "warm";
    /// <summary>Still warm, but not for long: an answer is cheap until <see cref="WarmUntil"/>.</summary>
    public const string Lapsing = "lapsing";
    public const string Lapsed = "lapsed";
    public const string Unknown = "unknown";

    /// <summary>The longest Claude keeps a prompt cache (its two lifetimes are 5 minutes and 1 hour).</summary>
    public static readonly TimeSpan ClaudeLongest = TimeSpan.FromHours(1);
    /// <summary>For agents that report no lifetime: the longest documented retention of the providers behind them.</summary>
    public static readonly TimeSpan OtherLongest = TimeSpan.FromHours(24);

    private static readonly TimeSpan LongestNotice = TimeSpan.FromMinutes(10);

    /// <summary>The one decision; every surface shows it and none makes its own.</summary>
    public static PromptCacheStatus Of(PromptCacheFacts facts, long threshold, DateTime now)
    {
        var rested = now - facts.RepliedAt;
        var warmUntil = facts.Lifetime is { } lifetime ? facts.RepliedAt + lifetime : (DateTime?)null;
        var state = warmUntil is { } until
            ? now >= until ? Lapsed : until - now <= Notice(facts.Lifetime!.Value) ? Lapsing : Warm
            : rested >= facts.LongestLifetime ? Lapsed : Unknown;
        var warns = state switch
        {
            // Of an unknown size only the rest is said.
            Lapsed => facts.ContextTokens is null || facts.ContextTokens >= threshold,
            Lapsing => facts.ContextTokens >= threshold,
            _ => false,
        };
        return new(state, facts.RepliedAt, warmUntil, facts.ContextTokens, warns);
    }

    /// <summary>How long before the end a cache counts as lapsing: the last quarter, at most ten minutes.</summary>
    private static TimeSpan Notice(TimeSpan lifetime) => lifetime / 4 < LongestNotice ? lifetime / 4 : LongestNotice;
}
