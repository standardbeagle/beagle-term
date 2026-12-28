namespace BeagleTerm.SessionServer.Settings;

internal sealed partial record ServerSettings
{
    internal const string PromptCacheWarnTokensName = "prompt-cache-warn-tokens";

    /// <summary>From how many context tokens an answer to an agent whose prompt cache lapsed is worth a warning.</summary>
    public int PromptCacheWarnTokens { get; init; } = 100_000;
}
