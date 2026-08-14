namespace BeagleTerm.SessionServer;

/// <summary>
/// Resolves environment overrides that redirect a well-known AI CLI to a different
/// executable, so tests can substitute a deterministic mock for the real binary.
/// <para>
/// This lived in <c>ClaudeSession.StartAsync</c> until the process:spawn migration removed
/// that class; the override went with it, which left the E2E suite with no way to inject
/// <c>mock-claude.js</c> and therefore no deterministic coverage of the Claude chat path.
/// It belongs on the server side of the bridge so the substitution also applies to a CLI
/// spawned on a WSL or SSH host, where the session server — not the GUI — owns the process.
/// </para>
/// </summary>
internal static class AiCliOverride
{
    /// <summary>Maps a spawn command to the environment variable that can override it.</summary>
    private static readonly Dictionary<string, string> EnvVarByCommand =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["claude"] = "BEAGLE_CLAUDE_PATH",
        };

    /// <summary>
    /// Applies any configured override for <paramref name="command"/>.
    /// The override value may name a bare executable ("/usr/bin/claude") or an interpreter
    /// plus a script ("node /path/mock-claude.js"); in the latter case the first token
    /// becomes the executable and the remainder is prepended to the argument list.
    /// Returns the inputs unchanged when no override is set.
    /// </summary>
    public static (string Command, string[] Args) Resolve(
        string command, string[]? args, Func<string, string?>? readEnv = null)
    {
        var effectiveArgs = args ?? Array.Empty<string>();

        if (!EnvVarByCommand.TryGetValue(command, out var envVar))
            return (command, effectiveArgs);

        readEnv ??= Environment.GetEnvironmentVariable;
        var overrideValue = readEnv(envVar);
        if (string.IsNullOrWhiteSpace(overrideValue))
            return (command, effectiveArgs);

        var tokens = overrideValue.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var resolvedCommand = tokens[0];
        var resolvedArgs = tokens.Length > 1
            ? new[] { tokens[1] }.Concat(effectiveArgs).ToArray()
            : effectiveArgs;

        return (resolvedCommand, resolvedArgs);
    }
}
