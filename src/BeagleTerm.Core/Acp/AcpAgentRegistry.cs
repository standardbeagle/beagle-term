namespace BeagleTerm.Acp;

/// <summary>
/// Maps a CLI name to the arguments that put that CLI into ACP mode — and nothing else.
/// <para>
/// Most coding CLIs speak ACP only when asked: <c>opencode</c> needs the <c>acp</c> subcommand,
/// <c>gemini</c> needs <c>--experimental-acp</c>. That flag is the single thing a user cannot be
/// expected to remember, and it is the only thing recorded here. Everything else about a session
/// — cwd, prompts, model, credentials — belongs to the caller, not to this table.
/// </para>
/// <para>
/// A command with no entry launches bare. That is the correct default for the dedicated ACP
/// adapters (<c>claude-code-acp</c> and friends), which speak the protocol on stdio immediately,
/// and it keeps an unknown agent usable without a code change: pass its flags explicitly
/// (<c>/acp my-agent --serve</c>) and they are honoured verbatim.
/// </para>
/// </summary>
public static class AcpAgentRegistry
{
    /// <summary>
    /// Activation arguments by CLI name, matched on the executable's file name so a fully
    /// qualified path (<c>/usr/local/bin/opencode</c>) resolves the same as a bare name.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string[]> ActivationArgs =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            // `opencode acp` — https://opencode.ai/docs/acp/
            // Matches AcpService.DefaultAgentCommand: this is what bare `/acp` launches.
            ["opencode"] = ["acp"],

            // `gemini --experimental-acp`
            ["gemini"] = ["--experimental-acp"],
            // `goose acp` — "Run Goose as an ACP agent server on stdio".
            ["goose"] = ["acp"],
        };

    /// <summary>
    /// Returns the activation arguments for <paramref name="command"/>, or an empty array when
    /// the command is not registered (launch bare).
    /// </summary>
    public static string[] GetActivationArgs(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return [];

        // Match on the file name so an absolute path or a .cmd/.exe shim still resolves. Either
        // separator ends a directory, on any host: this is a name match, not a file lookup, and
        // Path.GetFileName on Unix treats '\' as an ordinary character, so a Windows path
        // (C:\tools\opencode.cmd) matched nothing when the resolver ran on a Linux host.
        var trimmed = command.Trim();
        var name = Path.GetFileNameWithoutExtension(trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..]);
        return ActivationArgs.TryGetValue(name, out var args) ? args : [];
    }

    /// <summary>Whether the registry carries activation arguments for this command.</summary>
    public static bool IsRegistered(string command) => GetActivationArgs(command).Length > 0;

    /// <summary>Registered CLI names, for diagnostics and error messages.</summary>
    public static IReadOnlyCollection<string> KnownAgents => ActivationArgs.Keys.ToList();
}
