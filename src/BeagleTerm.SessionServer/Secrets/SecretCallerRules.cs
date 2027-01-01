namespace BeagleTerm.SessionServer.Secrets;

/// <summary>Who may call a <c>secret.*</c> method. A terminal is what <see cref="CallerIdentity.IsTerminal"/> says is one.</summary>
internal enum SecretCallerRule
{
    /// <summary>Every caller, terminals included.</summary>
    Anyone,

    /// <summary>The window, and a program of this user that shows no process token. A terminal is refused with <c>not-you</c>.</summary>
    NotATerminal,

    /// <summary>As <see cref="NotATerminal"/>, but for a terminal it is a question to the user in a local window.</summary>
    TerminalAsksUser,

    /// <summary>The user's window on this computer, and no terminal.</summary>
    LocalWindow,
}

/// <summary>
/// The caller rule of every <c>secret.*</c> method (docs/design/secrets/SPEC.md §4.1). <see cref="SecretRpcHandler"/> registers
/// each method with its rule from here, so one without a row cannot be registered.
/// </summary>
/// <remarks>
/// The rule knows a terminal by its token. A program of this user that shows none is answered: the boundary is the owner-only
/// socket.
/// </remarks>
internal static class SecretCallerRules
{
    public static readonly IReadOnlyDictionary<string, SecretCallerRule> All = new Dictionary<string, SecretCallerRule>(StringComparer.Ordinal)
    {
        // The vault. leasesFor, credential and recovery.create reply with a value or the recovery key.
        ["secret.list"] = SecretCallerRule.Anyone,
        ["secret.put"] = SecretCallerRule.NotATerminal,
        ["secret.update"] = SecretCallerRule.NotATerminal,
        ["secret.delete"] = SecretCallerRule.NotATerminal,
        ["secret.leasesFor"] = SecretCallerRule.NotATerminal,
        ["secret.credential"] = SecretCallerRule.NotATerminal,
        ["secret.store"] = SecretCallerRule.TerminalAsksUser,
        ["secret.setDelivery"] = SecretCallerRule.TerminalAsksUser,

        // What a host holds. resolve replies with values: it is what `bctl secret run` asks in a terminal.
        ["secret.lease"] = SecretCallerRule.NotATerminal,
        ["secret.revoke"] = SecretCallerRule.NotATerminal,
        ["secret.status"] = SecretCallerRule.Anyone,
        ["secret.resolve"] = SecretCallerRule.Anyone,
        ["secret.usage"] = SecretCallerRule.Anyone,

        // The window's side of a question to the user.
        ["secret.takeStore"] = SecretCallerRule.LocalWindow,
        ["secret.answerStore"] = SecretCallerRule.LocalWindow,

        // The recovery key, backups, the command after them, and restore. confirm and cancel need the id that create replied with.
        ["secret.recovery.create"] = SecretCallerRule.NotATerminal,
        ["secret.recovery.confirm"] = SecretCallerRule.Anyone,
        ["secret.recovery.cancel"] = SecretCallerRule.Anyone,
        ["secret.backup.status"] = SecretCallerRule.Anyone,
        ["secret.backup.configure"] = SecretCallerRule.TerminalAsksUser,
        ["secret.backup.now"] = SecretCallerRule.Anyone,
        ["secret.backup.hook.set"] = SecretCallerRule.TerminalAsksUser,
        ["secret.backup.hook.clear"] = SecretCallerRule.Anyone,
        ["secret.backup.hook.test"] = SecretCallerRule.Anyone,
        ["secret.backup.hook.log"] = SecretCallerRule.Anyone,
        ["secret.restore.inspect"] = SecretCallerRule.Anyone,
        ["secret.restore"] = SecretCallerRule.TerminalAsksUser,
    };
}
