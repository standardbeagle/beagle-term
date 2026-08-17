namespace BeagleTerm.Sessions;

/// <summary>
/// The session a command operates in.
///
/// <para>
/// Every command runs somewhere: a working directory, an environment, a host. That "somewhere"
/// is not a property of the command — it is a property of the <em>session</em>, and the session
/// server owns it (see <c>.claude/rules/tmux-architecture.md</c>). So a request names the
/// session it belongs to and stops there. It does not carry a resolved cwd, a resolved PATH, or
/// a host name, because the GUI is a thin client and every one of those answers is only true on
/// the host that will actually run the work.
/// </para>
///
/// <para>
/// <b>Why this is a type and not a convention.</b> Before it existed, each feature grew its own
/// optional <c>cwd</c> parameter and its own fallback for when the caller forgot it. ACP had
/// four — the message handler's default PowerShell session, the local channel's
/// <c>Directory.GetCurrentDirectory()</c>, the remote channel's context lookup, and the
/// service's own default. Four chances to invent an answer, none to report that no answer was
/// available. The visible result: <c>/acp opencode</c> started in the GUI's home directory
/// after the user had <c>cd</c>'d elsewhere, and the agent then loaded the wrong project's
/// config while looking like it worked. A missing scope must be a compile error, not a
/// directory.
/// </para>
///
/// <para>
/// <b>Overrides are sessions, not fields.</b> A command that needs different state does not get
/// a <c>cwd</c> override bolted onto its request — it gets a <em>derived</em> scope, which is a
/// side session cloned from its parent with deltas applied (<see cref="Derivation"/>). Keeping
/// the override inside the session concept means one resolution path for both cases, and it
/// leaves the parent session's own state untouched. Adding an override field to each request
/// type is how the fallback sprawl started.
/// </para>
///
/// <para>
/// New channels — a git channel, a database channel, anything that runs work somewhere — take
/// this and nothing else. They inherit cwd, environment and host resolution for free, and they
/// cannot acquire their own private fallback because there is nowhere to put one.
/// </para>
/// </summary>
public sealed record SessionScope
{
    /// <summary>
    /// The session this command runs in. Resolution is by this id alone, so it must name a
    /// session the server knows — see <c>SessionContextManager</c>, which accepts either the
    /// session id or the session-manager id that the GUI holds.
    /// </summary>
    public required string SessionId { get; init; }

    /// <summary>
    /// Non-null when this is a <em>derived</em> scope: a side session cloned from
    /// <see cref="SessionId"/> with these deltas applied on top of the parent's state. Null —
    /// the common case — means the session exactly as it stands.
    /// </summary>
    public SessionDerivation? Derivation { get; init; }

    /// <summary>Names a session directly, with no deltas.</summary>
    public static SessionScope For(string sessionId) => new() { SessionId = sessionId };

    /// <summary>
    /// A side session cloned from this one, starting in <paramref name="cwd"/>. The parent's
    /// own working directory is unaffected — this is a clone, not a mutation.
    /// </summary>
    public SessionScope DeriveAt(string cwd) =>
        this with { Derivation = (Derivation ?? new SessionDerivation()) with { Cwd = cwd } };
}

/// <summary>
/// Deltas a derived session applies over its parent's state. Every member is optional; an unset
/// member means "inherit". Grows as new session-derived state appears (environment overlays,
/// a different shell), which is the point: one place to add it, one place to resolve it.
/// </summary>
public sealed record SessionDerivation
{
    /// <summary>
    /// Working directory for the side session, ON THE HOST THAT RUNS THE WORK. A GUI-side path
    /// is meaningless on an SSH or WSL host, so this is only ever set by a caller that knows it
    /// is naming a path on the target host.
    /// </summary>
    public string? Cwd { get; init; }
}
