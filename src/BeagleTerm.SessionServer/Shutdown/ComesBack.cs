namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// The one rule for what may start again without anybody asking, after a stop, a crash, an update or a restart of the
/// computer: a command never does. Running one a second time can publish, delete or send something twice, and only its
/// user knows whether it would. So a shell opens again, an agent goes on with the conversation it had, an operation runs
/// again when whoever started it asked for that, and everything else is shown with "Run again".
/// </summary>
internal static class ComesBack
{
    /// <summary>Its terminal only opened a shell: the shell is opened again (and an agent that ran in it resumed there).</summary>
    public const string Shell = "shell";
    /// <summary>An agent whose conversation is known: that conversation is resumed. Its own command line is not run again: it may hold the first prompt.</summary>
    public const string Conversation = "conversation";
    /// <summary>Its starter asked for it to be run again (<c>process.spawn {rerun}</c>, <c>bctl op start --rerun</c>).</summary>
    public const string Asked = "asked";
    /// <summary>It stays ended until somebody presses "Run again".</summary>
    public const string No = "none";

    internal static string For(LedgerTerminal t) =>
        t.Kind == LedgerKinds.Exec ? No
        : IsChat(t) ? t.Resumable ? Conversation : No
        : t.Agent is not null && t.KnownConversation ? Conversation
        : t.Rerun ? Asked
        : t.PlainShell ? Shell
        : No;

    internal static bool IsChat(LedgerTerminal t) => t.Chat || t.Kind == LedgerKinds.Acp;

    /// <summary>
    /// The rule for a record a server from before it wrote, which has fewer facts: an agent's terminal only from its
    /// recorded conversation (the window and the daemon both look for one), nothing else on a guess. A line that resumes an
    /// agent does not prove a shell: <c>bash -lc "./deploy.sh; claude"</c> has one too, and opening it again runs the script.
    /// </summary>
    internal static string ForOlderRecord(ShutdownLedger.Entry e) =>
        e.Kind == LedgerKinds.Exec ? No
        : e.Chat == true || e.Kind == LedgerKinds.Acp ? e.Resumable == true ? Conversation : No
        : e.Agent is not null ? Conversation
        : No;
}
