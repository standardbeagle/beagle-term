namespace BeagleTerm.SessionServer;

/// <summary>
/// The account a Claude Code conversation runs on: the config folder it was started in. A conversation keeps it for life. Its resume is an
/// argv, which says nothing of accounts and comes by many ways (a window, a restart, a thread's next message), so the folder is
/// kept by the conversation's id in the daemon's transcript store, and given back where every program is started.
/// </summary>
internal static class ClaudeConversationAccount
{
    public const string Variable = "CLAUDE_CONFIG_DIR";
    private const string Kind = "claude-account";

    /// <summary>What a spawn is given for <paramref name="folder"/>; null for none.</summary>
    public static Dictionary<string, string>? EnvironmentFor(string? folder) => folder is null ? null : new() { [Variable] = folder };

    /// <summary>The default folder ("") is the one without the variable: claude takes an empty value for a folder's name.</summary>
    public static void Apply(IDictionary<string, string> environment, string folder)
    {
        if (folder.Length == 0) environment.Remove(Variable);
        else environment[Variable] = folder;
    }

    /// <summary>The conversation <paramref name="resume"/> names runs in <paramref name="folder"/>.</summary>
    public static void Keep(TranscriptStore store, ResumeCommand? resume, string? folder)
    {
        if (folder is not null && resume is not null && ConversationOf(resume.Argv) is { } id)
            store.Begin(Kind, id, new TranscriptHeader { Cwd = folder });
    }

    /// <summary>The folder kept for the conversation this argv runs in; null when it names none, or nobody picked one for it.</summary>
    public static async Task<string?> OfAsync(TranscriptStore store, IReadOnlyList<string> argv, CancellationToken ct)
    {
        if (ConversationOf(argv) is not { } id) return null;
        try { return (await store.LoadAsync(Kind, id, ct).ConfigureAwait(false))?.Header.Cwd; }
        catch (IOException ex)
        {
            ServerLog.Log($"claude account of {id}: its record could not be read ({ex.GetType().Name})");
            return null;
        }
    }

    private static string? ConversationOf(IReadOnlyList<string> argv) => ClaudeResumeArgv.OwnSessionId(argv)?.ToLowerInvariant();
}
