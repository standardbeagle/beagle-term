using BeagleTerm.Agents;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using BeagleTerm.Review;
using BeagleTerm.Utilities;

namespace BeagleTerm.Acp;

/// <summary>
/// Manages Agent Client Protocol (ACP) chat sessions against a configurable agent
/// command (e.g. <c>copilot --acp --stdio</c>, <c>agy acp</c> or <c>codex-acp</c>; see
/// <see cref="AcpAgentRegistry"/>). The frontend <c>AiChat.svelte</c> shell renders it like Claude.
///
/// Lives in BeagleTerm.Core so it runs both in-GUI (local channel) and inside the
/// SessionServer (remote WSL/SSH channel via <c>AcpRpcHandler</c>). The agent always runs
/// on whichever host owns the service instance, so remote sessions execute on the remote.
/// </summary>
public sealed class AcpService : IAsyncDisposable
{
    /// <summary>
    /// What bare <c>/acp</c> launches. Named WITHOUT activation arguments so the flags come from
    /// <see cref="AcpAgentRegistry"/> — one place decides how a given CLI is put into ACP mode,
    /// and the default cannot drift from what <c>/acp opencode</c> does.
    /// </summary>
    public const string DefaultAgentCommand = "opencode";

    /// <summary>
    /// Cap on what <c>fs/read_text_file</c> returns and <c>fs/write_text_file</c> accepts. The
    /// same figure as <c>FileRpcHandler.MaxFileBytes</c>: every path that moves a file through
    /// the daemon is bounded, so no one of them is the cheap way to make it allocate 2 GB.
    /// </summary>
    public const long MaxFsBytes = 50L * 1024 * 1024;

    private readonly ConcurrentDictionary<string, AcpSession> _sessions = new();
    private readonly Action<string>? _logger;

    /// <summary>
    /// Where agents' <c>terminal/*</c> requests run, or null where nothing can host them (the GUI's
    /// in-process fallback). Advertised at <c>initialize</c> as <c>clientCapabilities.terminal</c> only
    /// when set, so set it before the first session is created. See <see cref="IAcpTerminalHost"/>.
    /// </summary>
    public IAcpTerminalHost? Terminals { get; set; }

    /// <summary>
    /// Looks up a path in this host's store of attached files, with the picture's bytes when the second argument is true: null for
    /// a file that is not in the store. Null as a whole (the GUI's in-process fallback): a message's files are only named in its text.
    /// </summary>
    public Func<string, bool, CancellationToken, Task<AcpAttachedFile?>>? FindAttached { get; set; }

    /// <summary>The clock grants are aged by (<see cref="AcpTerminalGrants"/>); a test may fix it.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
    private int _disposed;

    public AcpService(Action<string>? logger = null)
    {
        _logger = logger;
    }

    /// <summary>
    /// How long the agent may say NOTHING during the handshake (<c>initialize</c>, then
    /// <c>session/new</c> or <c>session/load</c>) before the create is failed and the process
    /// stopped. On silence, not duration: every notification restarts it, so a <c>session/load</c>
    /// replaying a long conversation is never cut off for being slow. The caller's token cannot
    /// do this job — the daemon hands handlers its own lifetime token, so a binary that started
    /// and never spoke ACP left the create pending, and the process running, until shutdown.
    /// Generous because a first run can sit silent while a wrapper downloads the agent.
    /// </summary>
    internal TimeSpan HandshakeSilenceTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// The host's environment and identity for an agent it is about to launch (design D7): the session server gives
    /// the terminal environment without <c>auto</c> secrets and, when the chat has one, its identity. Null, or a null
    /// answer, launches on the inherited environment — the GUI's no-bridge fallback, which has no daemon to prove an
    /// identity to. The tools (<c>mcpServers</c>) are not part of it: the caller passes them to
    /// <see cref="CreateSessionAsync"/>, and the identity's lifetime is the caller's too (the daemon's
    /// <c>AgentChatCallers</c>, revoked when the chat ends).
    /// </summary>
    public Func<AcpLaunchRequest, AcpLaunchEnvironment?>? LaunchEnvironment { get; set; }

    /// <summary>
    /// The text of a failed agent request that may reach the client (<c>acp.error</c>). Only a
    /// message composed for the user, or the agent's own JSON-RPC error (which
    /// <see cref="AcpConnection"/> prefixes), goes out as written; a pipe or disposal failure
    /// names internals and is replaced with fixed text. The caller logs the original.
    /// </summary>
    internal static string PublicFailureText(Exception ex) => ex switch
    {
        AcpUserFacingException => ex.Message,
        InvalidOperationException when ex.Message.StartsWith("ACP error: ", StringComparison.Ordinal) => ex.Message,
        IOException or ObjectDisposedException => "The agent process is no longer running.",
        OperationCanceledException => "The request to the agent was cancelled.",
        _ => "The request to the agent failed.",
    };

    private void ReportFailure(string sessionId, string context, Exception ex)
    {
        _logger?.Invoke($"[ACP] {context} failed for {sessionId}: {CommandLog.Fault(ex)}");
        ErrorOccurred?.Invoke(sessionId, PublicFailureText(ex));
    }

    public event Action<string>? SessionCreated;                       // sessionId
    public event Action<string, string>? DeltaReceived;                // sessionId, content
    public event Action<string, string>? ReasoningDeltaReceived;       // sessionId, content
    /// <summary>
    /// A turn ended (or, after a resumed load, the agent is ready with no turn ended). Carries the
    /// turn state as <see cref="AgentTurnState.End(string?, Action, Action{AgentTurnAnnouncement}?, bool)"/>
    /// produced it, so a listener never reads a state from after a turn the next prompt began.
    /// </summary>
    public event Action<string, AgentTurnSnapshot>? SessionIdle;       // sessionId, state
    /// <summary>A turn began (B11). Raised outside the state lock, in state-version order with <see cref="SessionIdle"/>.</summary>
    public event Action<string, AgentTurnSnapshot>? TurnBegan;         // sessionId, state
    public event Action<string, string>? ErrorOccurred;               // sessionId, error
    public event Action<string, string, string, string>? ToolExecutionStarted;   // sessionId, toolCallId, title, argsJson
    public event Action<string, string, string, string>? ToolExecutionCompleted; // sessionId, toolCallId, title, status
    public event Action<string, string>? PermissionRequested;          // sessionId, requestJson
    /// <summary>
    /// A permission request BeagleTerm answered itself at the session's level (<see cref="AcpPermissionPolicy"/>):
    /// (sessionId, payload). The payload names the request, its tool call, the option chosen and the level, so the
    /// chat records it in its transcript — an approval the user did not click is still one they can read.
    /// </summary>
    public event Action<string, AcpAutoApproval>? PermissionAutoAnswered;

    /// <summary>
    /// A request the user has not answered is over, because the agent ended the tool call it was about (sessionId, requestId).
    /// GitHub Copilot does so to the calls beside one that is refused or always allowed, and never takes the request back.
    /// </summary>
    public event Action<string, string>? PermissionSettled;
    /// <summary>A line of the agent's was too long to take. <c>sessionId</c>.</summary>
    public event Action<string>? OutputLost;

    /// <summary>Awaited before more is read from an agent, so that a slow record holds it back instead of losing what it says.</summary>
    public Func<CancellationToken, ValueTask>? OutputRoom { get; init; }
    public event Action<string, int?>? SessionExited;                  // sessionId, exit code (null: not known)

    /// <summary>
    /// The agent is signed out (D9): raised once its <c>session/new</c> was refused for want of a
    /// login (the session is then kept, alive and signed out, so the chat can show what to run and a
    /// reattach shows it again), or when a turn or an <c>authenticate</c> is refused for that reason.
    /// </summary>
    public event Action<string, AcpSignInRequired>? SignInRequired;
    /// <summary>Agent settings reported at session/new, or changed later. (sessionId, options)</summary>
    public event Action<string, IReadOnlyList<AcpConfigOption>>? ConfigOptionsReceived;

    /// <summary>
    /// EVERY <c>session/update</c> notification, forwarded raw. (sessionId, sessionUpdate kind, update)
    ///
    /// <para>
    /// The typed events above name one concept each, which means a protocol variant nobody wrote a
    /// case for is silently dropped — and three of them were: <c>plan</c>,
    /// <c>available_commands_update</c> and <c>current_mode_update</c>, along with every
    /// non-terminal <c>tool_call_update</c>. That is exactly the information a user needs while an
    /// agent is working, so its absence showed up as a spinner with nothing behind it.
    /// </para>
    /// <para>
    /// Forwarding the raw update makes new variants cost nothing here or in either channel: the
    /// channel layer already carries (type, payload) pairs rather than one event per concept, so
    /// the renderer is the only place that needs to learn a new shape.
    /// </para>
    /// </summary>
    public event Action<string, string, JsonElement>? SessionUpdateReceived;

    /// <summary>
    /// A prompt was accepted and is about to be sent (sessionId, text). Raised once per turn,
    /// after <see cref="TurnBegan"/> and before anything the agent says in answer, so a transcript
    /// that records it holds the user's turn in its place. ACP agents do not echo a live prompt
    /// back; they send it as <c>user_message_chunk</c> only when a <c>session/load</c> replays it.
    /// </summary>
    public event Action<string, string>? PromptSent;

    /// <summary>
    /// The <see cref="SessionUpdateReceived"/> kind that carries one turn's token counts (the
    /// <c>usage</c> of the <c>session/prompt</c> result). Underscored: an extension name, never a
    /// kind the protocol defines.
    /// </summary>
    public const string TurnUsageKind = "_turn_usage";

    /// <summary>
    /// Resolve the agent executable + args from an explicit override, env var, or default.
    /// <para>
    /// A bare command name (<c>/acp opencode</c>) picks up its ACP activation arguments from
    /// <see cref="AcpAgentRegistry"/>, because a CLI that is not asked for ACP mode starts its
    /// normal interactive interface and never speaks the protocol. Arguments supplied by the
    /// caller are authoritative: if any are present the spec is used verbatim, so an explicit
    /// invocation can always override or bypass the registry.
    /// </para>
    /// <para>
    /// The spec is tokenized shell-style (see <see cref="SplitCommandLine"/>), so a quoted
    /// executable path with a space in it — <c>"C:\Program Files\Agent\agent.exe" --serve</c> —
    /// is one token. A plain whitespace split turned that into a command named
    /// <c>"C:\Program</c>, and the resolver then reported it missing.
    /// </para>
    /// </summary>
    public static (string command, string[] args) ResolveAgentCommand(string? overrideSpec)
    {
        var launch = ResolveAgent(overrideSpec);
        return (launch.Command, launch.Args);
    }

    /// <summary>
    /// Whether this agent command (or, when it is empty, <c>BEAGLE_ACP_COMMAND</c> or the default) would drive Claude
    /// through ACP (<see cref="AcpAgentRegistry.IsClaude"/>), which no create starts. False for a command that does not
    /// resolve at all: the create reports that itself.
    /// </summary>
    public static bool LaunchesClaude(string? overrideSpec)
    {
        try
        {
            var launch = ResolveAgent(overrideSpec);
            return AcpAgentRegistry.IsClaude(launch.Command, launch.Args);
        }
        catch (AcpUserFacingException) { return false; }
    }

    /// <summary>
    /// <see cref="ResolveAgentCommand"/> with the agent it named (<see cref="AcpAgentRegistry"/>), so the launch can
    /// apply what the registry records for it — its environment today, more of the launch as it grows.
    /// </summary>
    public static AcpAgentLaunch ResolveAgent(string? overrideSpec)
    {
        var spec = !string.IsNullOrWhiteSpace(overrideSpec)
            ? overrideSpec!
            : Environment.GetEnvironmentVariable("BEAGLE_ACP_COMMAND") is { Length: > 0 } env
                ? env
                : DefaultAgentCommand;

        var parts = SplitCommandLine(spec);
        if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0]))
            throw new AcpUserFacingException("Empty ACP agent command");

        // An agent's id becomes its program (`cursor` -> `agent acp`); its ACP-mode args go in front of the user's
        // options unless the user named ACP mode, and its allow-all flags become the chat's level (AcpAgentRegistry.Resolve).
        return AcpAgentRegistry.Resolve(parts[0], parts[1..]);
    }

    /// <summary>A launch as one line for a person (a message, the log): the program, then each argument, quoted when it has a space.</summary>
    internal static string LaunchLine(string command, IEnumerable<string> args)
        => string.Join(' ', new[] { command }.Concat(args).Select(a => a.Contains(' ') || a.Length == 0 ? $"\"{a}\"" : a));

    /// <summary>
    /// Splits a command line into tokens the way a POSIX shell would for the common cases:
    /// whitespace separates, double and single quotes group, a backslash escapes the next
    /// character inside double quotes or outside quotes. No expansion of any kind — the text
    /// is never handed to a shell, so there is nothing to inject into.
    /// </summary>
    public static string[] SplitCommandLine(string spec)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        char? quote = null;

        for (var i = 0; i < spec.Length; i++)
        {
            var c = spec[i];

            if (quote is { } q)
            {
                if (c == q) { quote = null; continue; }
                if (c == '\\' && q == '"' && i + 1 < spec.Length && (spec[i + 1] == '"' || spec[i + 1] == '\\'))
                {
                    current.Append(spec[++i]);
                    continue;
                }
                current.Append(c);
                continue;
            }

            if (c == '"' || c == '\'')
            {
                quote = c;
                inToken = true;
                continue;
            }

            if (c == '\\' && i + 1 < spec.Length && char.IsWhiteSpace(spec[i + 1]))
            {
                // "\ " — an escaped space, the other way a path with a space gets typed.
                current.Append(spec[++i]);
                inToken = true;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
                continue;
            }

            current.Append(c);
            inToken = true;
        }

        if (inToken) tokens.Add(current.ToString());
        return tokens.ToArray();
    }

    /// <summary>
    /// Launches the agent and performs the ACP handshake. When <paramref name="sendInitialPrompt"/>
    /// is true the initial prompt is sent automatically (local channel); the remote RPC handler
    /// sets it false so it can order the <c>acp.created</c> notification before any prompt output.
    /// </summary>
    /// <summary>
    /// The agent's own id for a session (from <c>session/new</c> or <c>session/load</c>), or null
    /// when unknown. This is the id a later <c>session/load</c> resumes by — distinct from
    /// <paramref name="sessionId"/>, which is the client's name for the chat.
    /// </summary>
    public string? AgentSessionIdOf(string sessionId)
        => _sessions.TryGetValue(sessionId, out var s) ? s.AcpSessionId : null;

    /// <summary>
    /// The agent can resume this session by its id (<c>session/load</c>, advertised at initialize). False when it cannot,
    /// or the session is unknown: a restart then starts a fresh conversation, with the transcript as the only continuity.
    /// </summary>
    public bool CanLoadSessionOf(string sessionId)
        => _sessions.TryGetValue(sessionId, out var s) && s.CanLoadSession && s.AcpSessionId is not null;

    /// <summary>
    /// Whether the agent took the conversation a create named (<c>session/load</c> answered), or null when the
    /// create named none or the session is unknown. False is a fresh conversation in place of the one asked for:
    /// the agent cannot load (no <c>loadSession</c> at initialize) or refused that id. Only a true here is a
    /// proven resume, and only a proven resume may be told to continue (it has nothing to continue otherwise).
    /// </summary>
    public bool? ContextRestoredOf(string sessionId)
        => _sessions.TryGetValue(sessionId, out var s) ? s.ContextRestored : null;

    /// <summary>
    /// The MCP servers a session's agent was given (names) and those withheld from it (name and reason), or null
    /// for an unknown session. Never a value: what the agent was handed stays on its stdin.
    /// </summary>
    public (IReadOnlyList<string> Offered, IReadOnlyList<AcpMcpWithheld> Withheld)? McpServersOf(string sessionId)
        => _sessions.TryGetValue(sessionId, out var s) ? (s.McpOffered, s.McpWithheld) : null;

    /// <param name="resumeAgentSessionId">
    /// An agent session id to resume via <c>session/load</c> instead of starting a new one. Used
    /// only when the agent advertises <c>loadSession</c> at initialize; otherwise a new session is
    /// started and the caller's recovered transcript is all the continuity there is.
    /// </param>
    /// <param name="permission">
    /// The chat's permission level from its first request (<see cref="AcpPermissionLevel"/>). The caller decides it
    /// (the daemon's <c>AcpPermissionAuthority</c>); a typed allow-all flag is already reflected in it.
    /// </param>
    public async Task<string> CreateSessionAsync(
        string? initialPrompt, string? cwd, string? command, string sessionId,
        bool sendInitialPrompt = true, CancellationToken ct = default,
        string? resumeAgentSessionId = null, AcpPermissionLevel permission = AcpPermissionLevel.Ask,
        IReadOnlyList<AcpMcpServer>? mcpServers = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        var launch = ResolveAgent(command);
        var (cmd, args) = (launch.Command, launch.Args);
        // Claude runs only through its own CLI (/claude, or a terminal), never through an ACP adapter.
        if (AcpAgentRegistry.IsClaude(cmd, args)) throw new AcpUserFacingException(AcpAgentRegistry.ClaudeNotAnAcpAgent);

        // No fallback. This was the last of the four places that could invent a directory for an
        // agent (see SessionScope), and the only one whose answer was this PROCESS's cwd — for a
        // daemon launched by wsl.exe that is a Windows-mapped path like /mnt/c/Windows, and the
        // agent would load the wrong project's config while looking like it worked. Both channels
        // resolve the cwd from the session before they get here; this refuses the rest.
        if (string.IsNullOrEmpty(cwd))
        {
            throw new ArgumentException(
                "An ACP agent needs the working directory of the session it runs in; " +
                "none was supplied.", nameof(cwd));
        }

        var workdir = cwd!;

        // Checked here rather than left to Process.Start, whose failure for a missing directory
        // is a Win32Exception naming nothing the user can act on. The directory was named by the
        // client (it is the session's own cwd), so echoing it back reveals nothing new.
        if (!Directory.Exists(workdir))
        {
            throw new AcpUserFacingException(
                $"The working directory '{workdir}' does not exist on the host that runs this agent.");
        }

        AcpSession? session = null;
        AcpConnection conn;
        // What is actually run, as process.spawn logs its own: an agent started in the wrong mode is a launch line away
        // from being diagnosed, and was invisible (the hub's hung `/acp agy` ran `agy --dangerously-skip-permissions`).
        _logger?.Invoke($"[ACP] launching {CommandLog.Name(cmd, args)} for {sessionId}" +
            (string.IsNullOrEmpty(resumeAgentSessionId) ? "" : " (resuming the agent's own session)"));
        // Merge order (D7): the host's process environment, then the registry's variables for this
        // agent, then its identity — so nothing the agent inherits or the registry names shadows who it is.
        var host = LaunchEnvironment?.Invoke(new AcpLaunchRequest(sessionId, workdir, cmd, launch.Agent));
        var overlay = AcpLaunchEnvironment.Overlay(launch.Agent?.Environment, host?.Identity);
        // opencode runs commands unasked unless its rules say otherwise, at every level: at Allow all the chat then records them.
        string? actsUnasked = null;
        if (launch.Agent?.Id == AcpAgentRegistry.Opencode)
        {
            var environment = AcpConnection.ComposeEnvironment(new System.Diagnostics.ProcessStartInfo { WorkingDirectory = workdir }.Environment, host?.Process, overlay);
            if (await OpencodeRules.ReadAsync(cmd, workdir, environment, (mcpServers ?? []).Select(m => m.Name), _logger, ct).ConfigureAwait(false) is { } rules)
                overlay[OpencodeRules.ContentVariable] = rules;
            else actsUnasked = OpencodeRules.Unread;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);   // it may have been while opencode was read
        }
        try
        {
            conn = AcpConnection.Launch(cmd, args, workdir, _logger, onExited: _ =>
            {
                if (session is not null) OnAgentExited(session);
            },
            environment: overlay,
            baseEnvironment: host?.Process,
            redact: host?.Redact,
            room: OutputRoom,
            onLost: () => OutputLost?.Invoke(sessionId));
        }
        // Said before "not installed": it is installed, and a rule stopped it.
        catch (Win32Exception ex) when (Policy.WindowsBlock.CodeOf(ex) is { } code)
        {
            throw new AcpUserFacingException(Policy.WindowsBlock.Say(CommandLog.Program(cmd), code), ex);
        }
        catch (Win32Exception ex)
        {
            // ENOENT / "The system cannot find the file specified": the executable itself. The
            // command is the user's own text, so naming it is safe and is the whole message.
            // A built-in agent (copilot, agy, opencode) says how to install it (AcpAgentRegistry).
            throw new AcpUserFacingException(AcpAgentRegistry.NotFoundMessage(cmd), ex);
        }

        session = new AcpSession(sessionId, conn, workdir) { Agent = launch.Agent, Command = cmd, Permission = permission, ActsUnasked = actsUnasked };
        // Bounded on silence — see HandshakeSilenceTimeout. Anything the agent says restarts it.
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var silence = HandshakeSilenceTimeout;
        conn.OnNotification = (method, prm) =>
        {
            try { handshake.CancelAfter(silence); }
            catch (ObjectDisposedException) { /* the handshake is already over */ }
            HandleNotification(session, method, prm);
        };
        conn.OnRequest = (method, prm) => HandleRequestAsync(session, method, prm);

        if (!_sessions.TryAdd(sessionId, session))
        {
            conn.Dispose();
            throw new InvalidOperationException($"ACP session ID collision: {sessionId}");
        }
        // Exit can arrive before session publication. It must never remove a different session.
        if (conn.HasExited) OnAgentExited(session);

        var resumed = false;
        handshake.CancelAfter(silence);
        try
        {
            var initRes = await conn.RequestAsync("initialize", new
            {
                protocolVersion = 1,
                clientCapabilities = new
                {
                    fs = new { readTextFile = true, writeTextFile = true },
                    // Boolean config options (codex-acp's fast mode) and compaction progress: the agent
                    // sends either only to a client that says it shows them.
                    session = AcpSessionSettings.ClientCapability,
                    // Questions mid-turn (codex-acp's plan-mode questions, agy's ask_question). An
                    // agent asks only a client that says it can answer (AcpQuestions).
                    elicitation = AcpQuestions.ClientCapability,
                    // Commands the agent runs become terminals the user can watch, scroll and stop
                    // (IAcpTerminalHost) — offered only where a host can run them beside the agent.
                    terminal = Terminals is not null,
                }
            }, handshake.Token).ConfigureAwait(false);

            // The agent lists how it can be authenticated. An agent that needs a login it has not
            // had fails at session/new with a message about its own internals, so the list is kept
            // to turn that into something the user can act on. opencode, for instance, answers
            // with "Run `opencode auth login` in the terminal", which is the entire fix.
            session.AuthMethods = ParseAuthMethods(initRes);

            // session/load is optional in ACP: the agent says at initialize whether it can. When it
            // can and the caller names a session, the conversation resumes on the agent's side
            // and its history arrives as ordinary session/update notifications. When it cannot,
            // fall through to a fresh session rather than fail — the recovered transcript the
            // caller already holds is the continuity, and a refusal would take even that.
            var canLoad = initRes.TryGetProperty("agentCapabilities", out var caps)
                && caps.ValueKind == JsonValueKind.Object
                && caps.TryGetProperty("loadSession", out var loadEl)
                && loadEl.ValueKind == JsonValueKind.True;
            session.CanLoadSession = canLoad;
            session.CanListSessions = AcpConversations.CanList(initRes);
            session.TakesPictures = AcpAttachments.TakesPictures(initRes);
            var resuming = canLoad && !string.IsNullOrEmpty(resumeAgentSessionId);
            var asked = resuming ? resumeAgentSessionId : null;

            // The MCP servers this agent is given, filtered by what it said it can reach: stdio always (the
            // spec makes it mandatory), http/sse only after mcpCapabilities said so. Values (a process token,
            // a secret) go onto the agent's stdin and nowhere else — the log names servers only.
            var (offered, withheld) = AcpMcpServers.ForAgent(mcpServers, AcpMcpCapabilities.From(initRes));
            session.McpOffered = offered.Select(s => s.Name).ToArray();
            session.McpWithheld = withheld;
            var mcpWire = AcpMcpServers.Wire(offered);
            if (mcpServers is { Count: > 0 })
                _logger?.Invoke($"[ACP] MCP servers for {sessionId}: {AcpMcpServers.Describe(offered)}"
                    + (withheld.Count > 0 ? $"; withheld {string.Join(", ", withheld.Select(w => $"{w.Name} ({w.Reason})"))}" : ""));

            JsonElement newRes = default;
            try
            {
                try
                {
                    newRes = resuming
                        ? await conn.RequestAsync("session/load", new
                        {
                            sessionId = resumeAgentSessionId,
                            cwd = workdir,
                            mcpServers = mcpWire
                        }, handshake.Token).ConfigureAwait(false)
                        : await conn.RequestAsync("session/new", new
                        {
                            cwd = workdir,
                            mcpServers = mcpWire
                        }, handshake.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (resuming && ex is not OperationCanceledException)
                {
                    // The agent no longer has that session (its own store aged it out, or a different
                    // install). Start fresh instead of reporting the resume as the failure of the chat.
                    _logger?.Invoke($"ACP session/load of {resumeAgentSessionId} failed ({CommandLog.Fault(ex)}); starting a new session");
                    resuming = false;
                    newRes = await conn.RequestAsync("session/new", new
                    {
                        cwd = workdir,
                        mcpServers = mcpWire
                    }, handshake.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (AcpSignIn.ClassifySessionNewFailure(ex, session.AuthMethods) is { } reason)
            {
                // D9: signed out is a STATE of the chat, not a failed create. The agent is alive and
                // initialized; it only lacks a login. The session is kept — journaled, attachable —
                // so the chat can say what to run, and a reload shows the same card. Retry re-creates.
                _logger?.Invoke($"[ACP] {sessionId} is signed out ({reason}): {CommandLog.Fault(ex)}");
                session.SignIn = AcpSignIn.For(reason, launch.Agent, cmd, session.AuthMethods) with { Conversation = asked };
            }

            if (session.SignIn is null)
            {
                // session/load's result carries no sessionId — the one we asked for IS the session.
                session.AcpSessionId = newRes.ValueKind == JsonValueKind.Object && newRes.TryGetProperty("sessionId", out var sidEl)
                    ? sidEl.GetString()
                    : resuming ? resumeAgentSessionId : null;

                if (session.AcpSessionId is null)
                    throw new InvalidOperationException("session/new returned no sessionId");
                resumed = resuming;
                if (!string.IsNullOrEmpty(resumeAgentSessionId)) session.ContextRestored = resumed;

                // The agent's configuration arrives HERE, in the session/new result — there is no
                // config file for this app to read. opencode reports `model` (drawn from the
                // user's own credentials), `mode` and `effort`, with the resolved value in
                // currentValue; an agent that still reports its mode or model only the older way
                // (`modes`, `models`) gets the same pickers (AcpSessionSettings).
                session.ConfigOptions = AcpSessionSettings.FromSessionResult(newRes);
                if (AcpSignIn.ClassifySession(launch.Agent, session.ConfigOptions) is { } reason)
                {
                    _logger?.Invoke($"[ACP] {sessionId} started without a model ({reason})");
                    session.SignIn = AcpSignIn.For(reason, launch.Agent, cmd, session.AuthMethods) with { Conversation = asked };
                }
            }
        }
        catch (Exception ex)
        {
            // Failed handshakes still own a process. Keep it addressable if strict stop fails.
            await CloseSessionAsync(session, CancellationToken.None).ConfigureAwait(false);
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                // The command is the user's own text, as in the not-found message above.
                throw new AcpUserFacingException(
                    $"The agent command '{LaunchLine(cmd, args)}' started but sent nothing for {(int)silence.TotalSeconds} seconds " +
                    "during the ACP handshake, so it was stopped. Check that it is being run in ACP mode.",
                    logMessage: $"{CommandLog.Name(cmd, args)} sent nothing for {(int)silence.TotalSeconds} seconds during the handshake and was stopped", ex);
            }
            throw;
        }

        // The handshake is over: stop restarting its deadline on every notification.
        conn.OnNotification = (method, prm) => HandleNotification(session, method, prm);

        SessionCreated?.Invoke(sessionId);

        // After created, like the options below: a chat binds the session before it hears it is signed out.
        if (session.SignIn is { } signIn)
        {
            SignInRequired?.Invoke(sessionId, signIn);
            return sessionId;
        }

        // After created, so the GUI has bound its sessionId before the options land.
        if (session.ConfigOptions.Count > 0)
            ConfigOptionsReceived?.Invoke(sessionId, session.ConfigOptions);

        // Accept edits is the agent's own mode as well, where that can be relied on; otherwise an agent whose own settings,
        // or the conversation it just resumed, start it in a mode that skips questions is asked to leave it, or the level
        // would promise questions nobody asks. Written before this returns, so ahead of the first prompt.
        _ = ApplyModeAsync(session, permission);

        // A load replays the conversation as deltas and then simply returns: no turn ended, so
        // nothing says the agent is idle, and a chat that took the deltas for a live answer sits
        // on "waiting for response" forever. State it: the history is in, the agent is ready.
        if (resumed)
            session.Turns.Announce(AgentTurnKinds.Ended, a => SessionIdle?.Invoke(sessionId, a.State));

        if (sendInitialPrompt && !string.IsNullOrEmpty(initialPrompt))
        {
            try { _ = StartTurn(sessionId, initialPrompt!); }
            catch (Exception ex) { ReportFailure(sessionId, "initial prompt", ex); }
        }

        return sessionId;
    }

    private void OnAgentExited(AcpSession exited)
    {
        if (!_sessions.TryRemove(new KeyValuePair<string, AcpSession>(exited.Id, exited))) return;

        // The agent is gone, so nothing will ever answer these — and nothing will ever read the
        // answer either. Released so the awaiting handlers unwind instead of being held by a
        // session that no longer exists.
        ReleasePendingPermissions(exited, "the agent exited");
        // Nothing is left to release its terminals; they end with it (what the chat shows of them stays).
        ReleaseTerminals(exited.Id);
        SessionExited?.Invoke(exited.Id, exited.Connection.ExitCode);
    }

    /// <summary>
    /// Sends a prompt and waits for the turn to end. Kept for callers that want the whole turn
    /// as one awaitable; RPC handlers use <see cref="StartTurn"/> so the request that carried
    /// the prompt can be answered as soon as the agent has ACCEPTED it — see there for why.
    /// </summary>
    public Task SendMessageAsync(string sessionId, string content) => StartTurn(sessionId, content);

    /// <summary>
    /// Begins a turn. Validation — unknown session, a turn already running — throws HERE,
    /// synchronously, so a handler can answer its request with a real error; the returned task
    /// is the turn itself and completes when the agent ends it.
    /// <para>
    /// A turn is long: <c>session/prompt</c> resolves only when the agent has finished answering,
    /// and it can block for minutes on a permission prompt. The daemon serialises every
    /// <c>acp.*</c> request for one session on one chain, so a handler that AWAITED the turn
    /// before replying held that chain for the whole turn — and the permission reply, the abort
    /// and the close all queued behind the very request they were needed to unblock. The turn
    /// was waiting on the user and the user's answer was waiting on the turn. Answering
    /// "accepted" immediately and letting <c>acp.idle</c> / <c>acp.error</c> report the end is
    /// what frees the chain.
    /// </para>
    /// <para>
    /// ACP allows one prompt in flight per session, so a second one is refused rather than sent:
    /// the agent would reject it with a message about its own state, and the first turn's output
    /// would be attributed to the wrong question.
    /// </para>
    /// </summary>
    /// <param name="accepted">
    /// Runs once the turn is claimed and its beginning announced, before the prompt is written — so anything it
    /// sends is ordered ahead of the turn's output. The daemon's prompt queue uses it to say which item went.
    /// </param>
    public Task StartTurn(string sessionId, string content, Action? accepted = null)
    {
        if (!_sessions.TryGetValue(sessionId, out var s))
            throw new KeyNotFoundException($"ACP session '{sessionId}' not found");
        // Signed out: the prompt cannot run, and the answer is the same card's text, not "not found".
        if (s.SignIn is { } signIn)
            throw new AcpSignedOutException(signIn);
        if (s.AcpSessionId is null)
            throw new KeyNotFoundException($"ACP session '{sessionId}' not found");

        // The claim and the Begin are one hold of the turn state's lock, so a StartTurn admitted the
        // instant RunTurnAsync clears the flag can only Begin after that End: its turnBegan is
        // queued behind the idle, never ahead of it (the page would drop the idle as older).
        s.Turns.BeginIf(() =>
            {
                if (Interlocked.CompareExchange(ref s.TurnInFlight, 1, 0) != 0) return false;
                Volatile.Write(ref s.CancelRequested, 0);
                return true;
            }, uncertain: false,
            a => TurnBegan?.Invoke(s.Id, a.State), out var claimed);
        if (!claimed)
            throw new AcpUserFacingException("The agent is still answering the previous prompt; wait for it to finish or stop it first.");
        // What was approved between turns does not carry into this one.
        s.TerminalGrants.EndTurn();

        accepted?.Invoke();
        PromptSent?.Invoke(s.Id, content);
        return RunTurnAsync(s, content);
    }

    /// <summary>Notes the files the user attached to this message, and gives back the pictures among them for an agent that takes some.</summary>
    private async Task<IReadOnlyList<object>> PicturesOfAsync(AcpSession s, string content)
    {
        var blocks = new List<object>();
        if (FindAttached is not { } find) return blocks;
        var room = AcpAttachments.MaxPromptBytes;
        foreach (var path in AcpAttachments.PathsIn(content))
        {
            try
            {
                if (await find(path, s.TakesPictures, CancellationToken.None).ConfigureAwait(false) is not { } file) continue;
                s.Attached[path] = 0;
                if (file.Picture is not { } picture || picture.Bytes.Length > room) continue;
                room -= picture.Bytes.Length;
                blocks.Add(new { type = "image", mimeType = picture.MimeType, data = Convert.ToBase64String(picture.Bytes) });
            }
            catch (Exception ex)
            {
                // The message still names the file.
                _logger?.Invoke($"[ACP] {s.Id}: an attached file could not be read: {ex.GetType().Name}");
            }
        }
        return blocks;
    }

    /// <summary>
    /// A plain read of nothing but files the user attached to this chat. Each is looked up again now: what was put in its place
    /// since then is not what the user gave.
    /// </summary>
    private async Task<bool> ReadsOnlyAttachedAsync(AcpSession s, ReviewRequest request, JsonElement prm)
    {
        if (request.Action != ReviewAction.Read || request.Unreadable is not null || request.Paths.Count == 0 || FindAttached is not { } find
            || !AcpReviewAdapter.IsPlainRead(prm)) return false;
        foreach (var named in request.Paths)
        {
            var path = named.StartsWith("file://", StringComparison.Ordinal) && Uri.TryCreate(named, UriKind.Absolute, out var uri) ? uri.LocalPath : named;
            if (!s.Attached.ContainsKey(path) || await find(path, false, CancellationToken.None).ConfigureAwait(false) is null) return false;
        }
        return true;
    }

    private async Task RunTurnAsync(AcpSession s, string content)
    {
        Exception? failure = null;
        string? stopReason = null;
        try
        {
            var pictures = await PicturesOfAsync(s, content).ConfigureAwait(false);
            // session/prompt resolves when the turn ends.
            Task<JsonElement> Prompt(IEnumerable<object> more)
            {
                lock (s.PromptGate)
                {
                    // Stopped while the files were read: the agent never hears of a prompt it would go on with alone.
                    if (s.CancelRequested == 1) return Task.FromResult(JsonSerializer.SerializeToElement(new { stopReason = "cancelled" }));
                    return s.Connection.RequestAsync("session/prompt", new
                    {
                        sessionId = s.AcpSessionId,
                        prompt = new object[] { new { type = "text", text = content } }.Concat(more).ToArray()
                    });
                }
            }
            JsonElement result;
            try { result = await Prompt(pictures).ConfigureAwait(false); }
            catch (AcpRpcErrorException ex) when (pictures.Count > 0 && ex.Code is -32600 or -32602)
            {
                // The agent takes pictures and its model does not (Codex): a refused request began nothing, and the text names the files.
                result = await Prompt([]).ConfigureAwait(false);
            }
            if (result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("stopReason", out var reason) && reason.ValueKind == JsonValueKind.String)
                stopReason = reason.GetString();

            // The turn's token counts are in its result (opencode, codex-acp, agy), not in any
            // update; dropping the result is why /acp showed context and cost but never tokens.
            // Forwarded as an update of BeagleTerm's own kind so it is journaled and replayed with
            // the rest, before the idle that ends the turn.
            if (result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                SessionUpdateReceived?.Invoke(s.Id, TurnUsageKind, usage.Clone());
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        // How the turn ended. ACP's stopReason says "cancelled" for a turn the client's session/cancel ended,
        // and an agent may instead fail the prompt it was asked to abandon: after Abort that is the cancel
        // too. The prompt queue sends an Interrupt & send only on an ending it can trust (ChatQueueService).
        var outcome = failure switch
        {
            null => stopReason == "cancelled" ? AgentTurnOutcomes.Cancelled : AgentTurnOutcomes.Done,
            // Nothing went wrong in the turn, so the queue goes on once the agent is back. Looked at before the cancel, which is also
            // asked for by "Send now": that prompt waits for the next agent. The user's own Stop is told to the queue by itself.
            AcpAgentGoneException => AgentTurnOutcomes.Exited,
            _ => Volatile.Read(ref s.CancelRequested) == 1 ? AgentTurnOutcomes.Cancelled : AgentTurnOutcomes.Failed,
        };

        if (outcome == AgentTurnOutcomes.Done) s.Answered = true;

        // The turn is over, and that is true BEFORE anyone is told. Clearing it after the events
        // (a finally) meant whoever heard idle found the session still busy: a prompt sent on idle
        // failed "still answering", acp.attached read busy for a turn that had ended (a reattached
        // chat stuck on its spinner), and a turn started from the idle handler had its flag
        // cleared from under it by the finally that ran next.
        //
        // The flag is cleared inside End's hold (B11): the idle carries the state End produced, and
        // a StartTurn racing it takes the same lock for its Begin, so it is queued after the idle.
        // Both on failure: the error is what happened, idle is that the turn is over. A client
        // that got only the error kept its spinner up for a turn that would never end. The two
        // are raised outside the lock, error first.
        // A turn's unused approvals end with it (AcpTerminalGrants): a later turn's terminal is asked about anew.
        s.TerminalGrants.EndTurn();
        s.Turns.End(outcome,
            () => Volatile.Write(ref s.TurnInFlight, 0),
            a =>
            {
                if (failure is not null) ReportFailure(s.Id, "session/prompt", failure);
                SessionIdle?.Invoke(s.Id, a.State);
                // A login that expired mid-session: the turn failed, and the chat is now signed out.
                if (failure is not null && AcpSignIn.IsAuthRequired(failure))
                    MarkSignedOut(s, AcpSignInReasons.AuthRequired);
            });
    }

    /// <summary>How long the agent may take over its list of conversations.</summary>
    internal TimeSpan ConversationsTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The earlier conversations of the session's agent in its folder (<c>session/list</c>), for one to be opened again. Asked of the
    /// running agent, beside a turn. An agent that says here that it needs a login has lost the one it had: the chat is signed out.
    /// </summary>
    public async Task<AcpConversationPage> ListConversationsAsync(string sessionId, string? query, string? cursor, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var s))
            throw new KeyNotFoundException($"ACP session '{sessionId}' not found");
        if (s.SignIn is { } signIn) throw new AcpSignedOutException(signIn);
        if (!s.CanListSessions || !s.CanLoadSession) return AcpConversationPage.Unsupported;
        if (cursor is { Length: > AcpConversations.MaxCursorChars }) throw new AcpUserFacingException("That page of the list is not known.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ConversationsTimeout);
        try
        {
            return await AcpConversations.ReadAsync(
                what => s.Connection.RequestAsync("session/list", what, deadline.Token),
                s.Cwd, s.AcpSessionId, query, string.IsNullOrEmpty(cursor) ? null : cursor).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new AcpUserFacingException("The agent did not answer with its conversations. Try again in a moment.", ex);
        }
        catch (Exception ex) when (AcpSignIn.IsAuthRequired(ex))
        {
            throw new AcpSignedOutException(MarkSignedOut(s, AcpSignInReasons.AuthRequired), ex);
        }
        catch (Exception ex) when (ex is AcpRpcErrorException or IOException)
        {
            throw new AcpUserFacingException(PublicFailureText(ex), ex);
        }
    }

    /// <summary>The session's turn state (B11), or null for an unknown session.</summary>
    public AgentTurnSnapshot? TurnState(string sessionId)
        => _sessions.TryGetValue(sessionId, out var s) ? s.Turns.Snapshot() : null;

    /// <summary>Whether a prompt is in flight for the session (false for an unknown session).</summary>
    public bool IsTurnInFlight(string sessionId)
        => _sessions.TryGetValue(sessionId, out var s) && Volatile.Read(ref s.TurnInFlight) == 1;

    /// <summary>The ids of permission requests the agent is still blocked on, for the session.</summary>
    public IReadOnlyList<string> PendingPermissionRequestIds(string sessionId)
        => _sessions.TryGetValue(sessionId, out var s) ? s.PendingPermissions.Keys.ToList() : [];

    public void Abort(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var s)) return;

        // Abort is the user saying "stop waiting", and an unanswered permission request is the
        // one thing that can make a turn wait indefinitely — so it has to be released here or
        // the button does not do what it says. The agent gets an error reply for the request it
        // is blocked on, which is what lets it act on the cancel it is about to receive.
        ReleasePendingPermissions(s, "the turn was aborted");

        lock (s.PromptGate)
        {
            if (Volatile.Read(ref s.TurnInFlight) == 1) Volatile.Write(ref s.CancelRequested, 1);

            if (s.AcpSessionId is not null)
            {
                try { s.Connection.Notify("session/cancel", new { sessionId = s.AcpSessionId }); }
                catch (Exception ex) { _logger?.Invoke($"[ACP] cancel could not be sent: {ex.Message}"); }
            }
        }
    }

    /// <summary>
    /// Changes one of the agent's negotiated settings (model, mode, effort ...).
    /// <para>
    /// The option is identified by <c>configId</c> — NOT <c>optionId</c>, which is what the
    /// option calls itself in the <c>session/new</c> result. Sending the wrong name fails with
    /// a bare "Invalid params" that names no field, so this asymmetry is worth stating: the
    /// key is <c>id</c> when the agent reports an option and <c>configId</c> when you set it.
    /// </para>
    /// <para>
    /// The reply carries the full updated option set, so it is applied directly rather than
    /// waiting for the <c>config_option_update</c> notification — the agent may or may not
    /// also send one, and the UI should not sit on a stale value in the meantime. Either way
    /// the agent remains the source of truth: what it reports back is what took effect, which
    /// need not be what was asked for.
    /// </para>
    /// </summary>
    public async Task SetConfigOptionAsync(
        string sessionId, string optionId, string value, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var s) || s.AcpSessionId is null)
            throw new KeyNotFoundException($"ACP session '{sessionId}' not found");

        var (method, parameters) = AcpSessionSettings.SetRequest(s.ConfigOptions, s.AcpSessionId, optionId, value);
        var sent = Interlocked.Increment(ref s.SettingsSent);
        JsonElement result;
        try
        {
            result = await s.Connection.RequestAsync(method, parameters, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("ACP error:", StringComparison.Ordinal))
        {
            // The agent refused the value. Its message is addressed to us about our request
            // ("Invalid params", "unknown model"), and the option/value are the user's own.
            throw new AcpUserFacingException(
                $"The agent did not accept '{value}' for '{optionId}': {ex.Message["ACP error:".Length..].Trim()}",
                logMessage: $"the agent did not accept the value given for '{optionId}' ({CommandLog.Fault(ex)})", ex);
        }

        // set_config_option answers with the full list; set_mode / set_model answer with nothing,
        // and their acceptance is the confirmation.
        lock (s.SettingsGate)
        {
            // Two settings can be on their way at once. The list that answers the later one holds both.
            var all = AcpSessionSettings.AfterConfigUpdate(s.ConfigOptions, result);
            if (all is not null && sent < s.SettingsTold) return;
            if ((all ?? AcpSessionSettings.AfterAccepted(s.ConfigOptions, optionId, value)) is not { } updated) return;
            if (all is not null) s.SettingsTold = sent;
            s.ConfigOptions = updated;
        }
        ConfigOptionsReceived?.Invoke(sessionId, s.ConfigOptions);
    }

    /// <summary>The agent's settings as last reported, or null when there is no such session.</summary>
    public IReadOnlyList<AcpConfigOption>? ConfigOptionsOf(string sessionId)
        => _sessions.TryGetValue(sessionId, out var s) ? s.ConfigOptions : null;

    /// <summary>The session's permission level, or null when there is no such session.</summary>
    public AcpPermissionLevel? PermissionOf(string sessionId)
        => _sessions.TryGetValue(sessionId, out var s) ? s.Permission : null;

    /// <summary>The registry's entry for the session's agent; null for one it does not know, or no such session.</summary>
    public AcpAgentDefinition? AgentOf(string sessionId) => _sessions.TryGetValue(sessionId, out var s) ? s.Agent : null;

    /// <summary>The agent's current mode by name when it skips questions the session's level promises, else null.</summary>
    public string? SkipsQuestionsOf(string sessionId, IReadOnlyList<AcpConfigOption> options)
        => _sessions.TryGetValue(sessionId, out var s)
            ? AcpPermissionPolicy.SkipsQuestions(s.Permission, options, s.Agent) ?? (s.Permission == AcpPermissionLevel.AllowAll ? null : s.ActsUnasked)
            : AcpPermissionPolicy.SkipsQuestions(AcpPermissionLevel.Ask, options);

    /// <summary>
    /// Changes the session's permission level, mid-turn included. Requests already waiting on the user that the new
    /// level approves are answered now (each raising <see cref="PermissionAutoAnswered"/>), so choosing Allow all on a
    /// blocked chat unblocks it; the agent's mode follows where it has a matching one (<see cref="AcpPermissionPolicy.ModeFor"/>).
    /// Who may change it is the caller's rule, not this method's. Returns the requests it answered.
    /// </summary>
    /// <summary>The user's standing answer for (the chat's directory, a request's fingerprint). Null: there is no store.</summary>
    public Func<string, string, ReviewRuleAnswer?>? ReviewRuleFor { get; set; }

    internal ActionReviewer Reviewer { get; set; } = new();

    /// <summary>A request the reviewer saw lately in this chat, so a standing answer is made from the request itself.</summary>
    public ReviewVerdict? ReviewOf(string sessionId, string requestId) =>
        _sessions.TryGetValue(sessionId, out var s) && s.Reviews.TryGetValue(requestId, out var v) ? v : null;

    /// <summary>The directory a session runs in.</summary>
    public string? CwdOf(string sessionId) => _sessions.TryGetValue(sessionId, out var s) ? s.Cwd : null;

    /// <summary>What the level says of a request: answer it with this option, or ask the user. The verdict at Review.</summary>
    private async Task<(AcpPermissionOptionChoice? Choice, ReviewVerdict? Verdict)> DecideAsync(
        AcpSession s, AcpPermissionLevel level, string requestId, JsonElement? prm)
    {
        if (level != AcpPermissionLevel.Review && AcpPermissionPolicy.AutoAnswer(level, prm, s.Cwd, s.Agent) is { } byLevel) return (byLevel, null);
        var request = AcpReviewAdapter.From(prm, s.Cwd);
        if (prm is { } read && await ReadsOnlyAttachedAsync(s, request, read).ConfigureAwait(false) && AcpPermissionPolicy.AllowOnceOption(read) is { } given)
            return (given, ReviewVerdict.Allowed("you attached this file"));
        // Below Review nothing is judged: only what the user said of exactly this request in this project counts.
        var verdict = level == AcpPermissionLevel.Review
            ? await ReviewAsync(s, request).ConfigureAwait(false) : ActionReviewer.Standing(request, FactsOf(s));
        s.KeepReview(requestId, verdict);
        // Allowed, but the agent offers no allow option that can be told apart: the user's after all.
        return (verdict.Allow && prm is { } p ? AcpPermissionPolicy.AllowOnceOption(p) : null, verdict);
    }

    private Task<ReviewVerdict> ReviewAsync(AcpSession s, ReviewRequest request) => Reviewer.ReviewAsync(request, FactsOf(s));

    private ReviewFacts FactsOf(AcpSession s) => new()
    {
        ChatCwd = s.Cwd,
        EditedByAgent = s.EditedTooMany ? null : s.Edited.Keys.ToArray(),
        RuleFor = ReviewRuleFor is { } rule ? key => rule(s.Cwd, key) : null,
    };

    public async Task<IReadOnlyList<string>> SetPermissionAsync(string sessionId, AcpPermissionLevel level, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var s))
            throw new KeyNotFoundException($"ACP session '{sessionId}' not found");
        s.Permission = level;
        var answered = new List<string>();
        foreach (var (requestId, request) in s.PendingRequests.ToArray())
        {
            var (decided, verdict) = await DecideAsync(s, level, requestId, request).ConfigureAwait(false);
            if (decided is not { } choice || s.Permission != level) continue;
            if (!s.PendingPermissions.TryRemove(requestId, out var tcs)) continue;
            s.PendingRequests.TryRemove(requestId, out _);
            if (!tcs.TrySetResult(AutoOutcome(verdict is not null, choice.OptionId))) continue;
            answered.Add(requestId);
            PermissionAutoAnswered?.Invoke(s.Id, AcpAutoApproval.For(requestId, request, choice, level) with { Reason = verdict?.Reason, Subject = verdict?.Subject });
        }
        await ApplyModeAsync(s, level, ct).ConfigureAwait(false);
        return answered;
    }

    /// <summary>
    /// Puts the agent in the mode <paramref name="level"/> maps to, if any. A refusal is logged and left: BeagleTerm's own
    /// answers do not depend on the agent's mode, and a mode that skips questions is named in the chat (<see cref="SkipsQuestionsOf"/>).
    /// </summary>
    private async Task ApplyModeAsync(AcpSession s, AcpPermissionLevel level, CancellationToken ct = default)
    {
        // Both are sent before the first answer is waited for: a new chat's are on the wire ahead of its first prompt.
        await Task.WhenAll(AcpPermissionPolicy.SettingsFor(level, s.ConfigOptions, s.Agent).Select(async change =>
        {
            try { await SetConfigOptionAsync(s.Id, change.OptionId, change.Value, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger?.Invoke($"[ACP] {s.Id}: the agent did not take {change.OptionId} '{change.Value}' for {AcpPermissionPolicy.Wire(level)}: {ex.GetType().Name}");
            }
        }).ToList()).ConfigureAwait(false);
    }

    /// <summary>The selected outcome on the wire. One given to exactly this request, by review or standing answer, is told apart from a person's.</summary>
    private static object AutoOutcome(bool toThisRequestOnly, string optionId)
    {
        var chosen = new { outcome = "selected", optionId };
        return toThisRequestOnly ? new ReviewAnswer(chosen) : new { outcome = chosen };
    }

    /// <summary>A permission answer BeagleTerm's review or a standing answer gave (its shape is the protocol's: one <c>outcome</c>).</summary>
    private sealed record ReviewAnswer([property: System.Text.Json.Serialization.JsonPropertyName("outcome")] object Outcome);

    /// <summary>
    /// Answers a permission request. Returns false when there was nothing to answer — an id
    /// already answered, released by an abort, or never issued — so a caller can say so rather
    /// than report success for a click that changed nothing. <paramref name="taken"/> runs before the agent has the
    /// answer: what it records stands ahead of all that the agent does with it.
    /// </summary>
    public bool RespondPermission(
        string sessionId, string requestId, string? optionId, bool cancelled, AcpQuestionAnswer? answer = null, Action<AcpAsk?>? taken = null)
    {
        if (!_sessions.TryGetValue(sessionId, out var s)) return false;
        if (!s.PendingPermissions.TryRemove(requestId, out var tcs)) return false;
        s.PendingRequests.TryRemove(requestId, out _);

        // An agent's question waits on the same table; its reply has its own shape.
        s.Asks.TryRemove(requestId, out var ask);
        try { taken?.Invoke(ask); }
        finally
        {
            object outcome = cancelled || optionId is null
                ? new { outcome = "cancelled" }
                : new { outcome = "selected", optionId };
            tcs.TrySetResult(ask is null ? new { outcome } : ask.Reply(optionId, cancelled, answer));
        }
        return true;
    }

    /// <summary>
    /// Closes only after confirmed process exit. A failed stop retains the session for retry.
    /// False when there was no such session. There is deliberately no synchronous form: the GUI's
    /// in-process channel reaches this from a message handler, and a blocking close parked the
    /// WebSocket read thread for the stop's 5s plus a kill.
    /// </summary>
    public async Task<bool> CloseSessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (StopFailureForTest is { } fail) await fail(sessionId).ConfigureAwait(false);
        if (!_sessions.TryGetValue(sessionId, out var s)) return false;
        await CloseSessionAsync(s, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Test seam: forces a stop failure so the caller's cleanup-rollback runs.</summary>
    internal Func<string, Task>? StopFailureForTest { get; set; }

    private async Task CloseSessionAsync(AcpSession s, CancellationToken ct)
    {
        await s.Connection.StopAsync(ct).ConfigureAwait(false);
        _sessions.TryRemove(new KeyValuePair<string, AcpSession>(s.Id, s));
        ReleasePendingPermissions(s, "the session was closed");
        ReleaseTerminals(s.Id);
        s.Connection.Dispose();
    }

    /// <summary>Whether the session has a terminal whose command still runs (the chat counts as working).</summary>
    public bool HasRunningTerminals(string sessionId) => Terminals?.HasRunning(sessionId) == true;

    /// <summary>
    /// The user's Stop on a terminal block: the spec's <c>terminal/kill</c>, so the agent still reads
    /// the output and the exit status, and still releases it. False when the chat has no such terminal.
    /// </summary>
    public async Task<bool> KillTerminalAsync(string sessionId, string terminalId, CancellationToken ct = default)
    {
        if (Terminals is not { } host) return false;
        try
        {
            await host.KillAsync(sessionId, terminalId, ct).ConfigureAwait(false);
            return true;
        }
        catch (KeyNotFoundException) { return false; }
    }

    private void ReleaseTerminals(string sessionId)
    {
        if (Terminals is not { } host) return;
        _ = Task.Run(async () =>
        {
            try { await host.ReleaseAllAsync(sessionId).ConfigureAwait(false); }
            catch (Exception ex) { _logger?.Invoke($"[ACP] releasing the terminals of {sessionId} failed: {ex.GetType().Name}"); }
        });
    }

    /// <summary>
    /// Fails every permission request this session is still waiting on.
    ///
    /// <para>
    /// A permission request is the agent asking US a question and blocking on the answer. The
    /// task returned by <see cref="HandlePermissionRequestAsync"/> is what eventually replies to
    /// it, and nothing else ever completes that task — so if the answer never arrives, the agent
    /// waits forever and the UI shows a tool call that never finishes. Closing the session did
    /// not release it either, which is the part that made it unrecoverable: there was no action
    /// available to the user that would end the wait.
    /// </para>
    /// <para>
    /// Failing the task makes <c>AcpConnection</c> send a JSON-RPC error back, which is the reply
    /// the agent is blocked on. Compare <c>CredentialPromptService</c>, the other blocking prompt
    /// in this codebase: it bounds its wait and cleans up in a finally, and this did neither.
    /// </para>
    /// </summary>
    private static void ReleasePendingPermissions(AcpSession session, string reason)
    {
        foreach (var requestId in session.PendingPermissions.Keys.ToList())
        {
            if (!session.PendingPermissions.TryRemove(requestId, out var pending)) continue;
            session.PendingRequests.TryRemove(requestId, out _);
            // A question is answered "cancel", which its reply has for exactly this: the user did not
            // answer. Never an error, which Cursor takes as consent to its plan.
            if (session.Asks.TryRemove(requestId, out var ask))
                pending.TrySetResult(ask.Reply(null, true, null));
            else
                pending.TrySetException(new OperationCanceledException($"Permission request abandoned: {reason}."));
        }
    }

    /// <summary>Whether a session with the given id exists (used by remote owner cleanup).</summary>
    public bool HasSession(string sessionId) => _sessions.ContainsKey(sessionId);

    /// <summary>
    /// Drops a session from tracking WITHOUT stopping its process. For a create whose cleanup
    /// stop failed: the process is unreachable either way, and keeping it registered makes its
    /// id unusable forever. The orphan is disposed, not killed — a wedged agent dies with the
    /// daemon at the latest.
    /// </summary>
    internal bool ForgetSession(string sessionId)
    {
        if (!_sessions.TryRemove(sessionId, out var s)) return false;
        try { s.Connection.Dispose(); }
        catch (Exception ex) { _logger?.Invoke($"!! orphan ACP session dispose failed: {ex.GetType().Name}"); }
        return true;
    }

    /// <summary>
    /// Every live session on this host: (sessionId, cwd). The service does not track which client
    /// owns one — that is the caller's bookkeeping — so this is deliberately just what exists.
    /// </summary>
    public IReadOnlyList<(string SessionId, string Cwd)> ListSessions()
    {
        var list = new List<(string, string)>(_sessions.Count);
        foreach (var (id, session) in _sessions)
            list.Add((id, session.Cwd));
        return list;
    }

    /// <summary>
    /// Authenticates with the agent using one of the methods it advertised at initialize.
    /// Only useful for methods the agent can complete without a terminal of its own; the rest
    /// describe a command the user runs, which is why the description is surfaced verbatim.
    /// </summary>
    public async Task AuthenticateAsync(string sessionId, string methodId, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var s))
            throw new KeyNotFoundException($"ACP session '{sessionId}' not found");

        try
        {
            await s.Connection.RequestAsync("authenticate", new { methodId }, ct).ConfigureAwait(false);
        }
        catch (AcpRpcErrorException ex)
        {
            // The agent refused the sign-in itself. Typed, so the caller renders the card, not the agent's error.
            _logger?.Invoke($"[ACP] authenticate ({methodId}) refused for {sessionId}: {CommandLog.Fault(ex)}");
            throw new AcpSignedOutException(MarkSignedOut(s, AcpSignInReasons.AuthenticateFailed), ex);
        }
    }

    /// <summary>What the session is waiting on to sign in, or null when it is signed in (or unknown).</summary>
    public AcpSignInRequired? SignInOf(string sessionId)
        => _sessions.TryGetValue(sessionId, out var s) ? s.SignIn : null;

    private AcpSignInRequired MarkSignedOut(AcpSession s, string reason)
    {
        var signIn = AcpSignIn.For(reason, s.Agent, s.Command, s.AuthMethods) with
        {
            Conversation = s.CanLoadSession && (s.Answered || s.ContextRestored == true) ? s.AcpSessionId : null,
        };
        s.SignIn = signIn;
        SignInRequired?.Invoke(s.Id, signIn);
        return signIn;
    }

    /// <summary>Auth methods from the initialize result; empty when the agent needs none.</summary>
    private static IReadOnlyList<AcpAuthMethod> ParseAuthMethods(JsonElement initResult)
    {
        if (initResult.ValueKind != JsonValueKind.Object
            || !initResult.TryGetProperty("authMethods", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var methods = new List<AcpAuthMethod>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = GetString(el, "id");
            if (string.IsNullOrEmpty(id)) continue;
            methods.Add(new AcpAuthMethod
            {
                Id = id!,
                Name = GetString(el, "name") ?? id!,
                Description = GetString(el, "description")
            });
        }
        return methods;
    }

    private void HandleNotification(AcpSession session, string method, JsonElement? prm)
    {
        if (method != "session/update" || prm is not { } p || p.ValueKind != JsonValueKind.Object)
            return;
        if (!p.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object
            || !update.TryGetProperty("sessionUpdate", out var kindEl))
            return;

        var kind = kindEl.GetString() ?? "";

        // Raised for EVERY variant, before the typed handling below, so a kind with no case here
        // still reaches the client. Cloned because the caller's JsonDocument is disposed on return.
        SessionUpdateReceived?.Invoke(session.Id, kind, update.Clone());

        switch (kind)
        {
            // A subagent's words are for the agent that started it, not part of its answer to the user.
            case "agent_message_chunk" or "agent_thought_chunk" when AcpSubagent.Said(update):
                break;
            case "agent_message_chunk":
                DeltaReceived?.Invoke(session.Id, ExtractText(update));
                break;
            case "config_option_update":
            {
                // The agent reports the change it actually applied — it stays authoritative,
                // so re-read rather than assuming our requested value took effect.
                if (AcpSessionSettings.AfterConfigUpdate(session.ConfigOptions, update) is { } options)
                {
                    session.ConfigOptions = options;
                    ConfigOptionsReceived?.Invoke(session.Id, options);
                }
                break;
            }
            case "current_mode_update":
            {
                // The older way an agent says its mode changed (its own /plan, an approval it
                // escalated). Shown only where the mode came from the `modes` block; otherwise
                // the agent's config_option_update carries it.
                if (AcpSessionSettings.AfterModeUpdate(session.ConfigOptions, update) is { } options)
                {
                    session.ConfigOptions = options;
                    ConfigOptionsReceived?.Invoke(session.Id, options);
                }
                break;
            }
            case "agent_thought_chunk":
                ReasoningDeltaReceived?.Invoke(session.Id, ExtractText(update));
                break;
            case "tool_call":
            {
                // What the agent changes is noted whether or not it asked: a later `npm test` runs it.
                foreach (var file in AcpReviewAdapter.Edited(update)) session.NoteEdited(file);
                var toolCallId = GetString(update, "toolCallId") ?? "";
                var title = GetString(update, "title") ?? GetString(update, "kind") ?? "tool";
                var argsJson = update.TryGetProperty("rawInput", out var ri) ? ri.GetRawText() : "{}";
                ToolExecutionStarted?.Invoke(session.Id, toolCallId, title, argsJson);
                break;
            }
            case "tool_call_update":
            {
                foreach (var file in AcpReviewAdapter.Edited(update)) session.NoteEdited(file);
                var status = GetString(update, "status");
                if (status is "completed" or "failed")
                {
                    var toolCallId = GetString(update, "toolCallId") ?? "";
                    var title = GetString(update, "title") ?? "tool";
                    SettleRequestsOf(session, toolCallId);
                    ToolExecutionCompleted?.Invoke(session.Id, toolCallId, title, status);
                }
                break;
            }
        }
    }

    /// <summary>Answers what is still asked about a tool call that is over with "cancelled": nobody's answer changes it now.</summary>
    private void SettleRequestsOf(AcpSession session, string toolCallId)
    {
        if (toolCallId.Length == 0) return;
        foreach (var (requestId, request) in session.PendingRequests.ToArray())
        {
            if (!request.TryGetProperty("toolCall", out var call) || GetString(call, "toolCallId") != toolCallId) continue;
            if (RespondPermission(session.Id, requestId, optionId: null, cancelled: true)) PermissionSettled?.Invoke(session.Id, requestId);
        }
    }

    private async Task<object?> HandleRequestAsync(AcpSession session, string method, JsonElement? prm)
    {
        switch (method)
        {
            case "session/request_permission":
            {
                var turn = session.TerminalGrants.Turn;
                var answer = await HandlePermissionRequestAsync(session, prm).ConfigureAwait(false);
                // An approved execute tool call covers the terminal that runs it (AcpTerminalGrants) — when a person, or
                // Allow all, approved it. A review's yes is to one request as BeagleTerm read it, so at Review the terminal
                // is reviewed itself, by the same rules, rather than matched against what was announced.
                if (answer is not ReviewAnswer) session.TerminalGrants.Observe(prm, answer, turn, session.Cwd, UtcNow());
                return answer;
            }

            case "terminal/create" when Terminals is not null:
                return await CreateTerminalAsync(session, prm).ConfigureAwait(false);

            case "terminal/output" when Terminals is { } host:
            {
                var output = host.Output(session.Id, RequireTerminalId(prm));
                var reply = new Dictionary<string, object?> { ["output"] = output.Output, ["truncated"] = output.Truncated };
                // Present only once the command has exited, as the spec has it.
                if (output.ExitStatus is { } exit)
                    reply["exitStatus"] = new { exitCode = exit.ExitCode, signal = exit.Signal };
                return reply;
            }

            case "terminal/wait_for_exit" when Terminals is { } host:
            {
                var exit = await host.WaitForExitAsync(session.Id, RequireTerminalId(prm), CancellationToken.None).ConfigureAwait(false);
                return new { exitCode = exit.ExitCode, signal = exit.Signal };
            }

            case "terminal/kill" when Terminals is { } host:
                await host.KillAsync(session.Id, RequireTerminalId(prm), CancellationToken.None).ConfigureAwait(false);
                return new { };

            case "terminal/release" when Terminals is { } host:
                await host.ReleaseAsync(session.Id, RequireTerminalId(prm), CancellationToken.None).ConfigureAwait(false);
                return new { };

            case "elicitation/create":
                return await HandleQuestionAsync(session, prm).ConfigureAwait(false);

            case AcpCursorRequests.AskQuestion or AcpCursorRequests.CreatePlan:
                return await HandleCursorRequestAsync(session, method, prm).ConfigureAwait(false);

            case "fs/read_text_file":
                await GateFileAsync(session, ResolvePath(session.Cwd, GetString(prm, "path")), write: false).ConfigureAwait(false);
                return await ReadTextFileAsync(session, prm).ConfigureAwait(false);

            case "fs/write_text_file":
            {
                var path = ResolvePath(session.Cwd, GetString(prm, "path"));
                var content = GetString(prm, "content") ?? "";
                if ((long)content.Length * sizeof(char) > MaxFsBytes)
                    throw new InvalidOperationException($"content exceeds the {MaxFsBytes} byte limit");
                await GateFileAsync(session, path, write: true).ConfigureAwait(false);
                session.NoteEdited(path);
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                await BeagleTerm.Utilities.AtomicFile.WriteAllTextAsync(path, content).ConfigureAwait(false);
                return null;
            }

            default:
                throw new NotSupportedException($"Unhandled ACP request: {method}");
        }
    }

    /// <summary>
    /// <c>fs/read_text_file</c> with the protocol's optional <c>line</c> (1-based) and
    /// <c>limit</c> (line count). Both were ignored, so an agent that asked for twenty lines of a
    /// log got the whole log — into its context window, and into this process's memory with no
    /// bound at all. The byte cap applies after slicing and is the same one every other file
    /// path in the daemon enforces.
    /// </summary>
    private static async Task<object?> ReadTextFileAsync(AcpSession session, JsonElement? prm)
    {
        var path = ResolvePath(session.Cwd, GetString(prm, "path"));
        var startLine = GetInt(prm, "line");
        var limit = GetInt(prm, "limit");

        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException("File not found", path);

        // Whole-file, no slice: reject up front rather than allocate and then discard.
        if (startLine is null && limit is null && info.Length > MaxFsBytes)
            throw new InvalidOperationException($"file exceeds the {MaxFsBytes} byte limit");

        if (startLine is null && limit is null)
            return new { content = await File.ReadAllTextAsync(path).ConfigureAwait(false) };

        var first = Math.Max(1, startLine ?? 1);
        var remaining = limit is > 0 ? limit.Value : int.MaxValue;
        var sb = new StringBuilder();
        var lineNo = 0;
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        // The limit is enforced while consuming: a skipped line is discarded unstored, and a
        // requested one is capped at the budget, so no line is ever materialized whole.
        var lines = new BeagleTerm.Utilities.BoundedLineReader(reader, (int)(MaxFsBytes / sizeof(char)));
        while (remaining > 0 && await lines.ReadLineAsync(keep: lineNo + 1 >= first).ConfigureAwait(false) is { } bounded)
        {
            lineNo++;
            if (lineNo < first) continue;
            if (bounded.Overflowed)
                throw new InvalidOperationException($"requested range exceeds the {MaxFsBytes} byte limit");
            sb.Append(bounded.Text).Append('\n');
            remaining--;
            if ((long)sb.Length * sizeof(char) > MaxFsBytes)
                throw new InvalidOperationException($"requested range exceeds the {MaxFsBytes} byte limit");
        }
        return new { content = sb.ToString() };
    }

    /// <summary>Bounds on a <c>terminal/create</c>, checked before anything is started.</summary>
    internal const int MaxTerminalArgs = 1024;
    internal const int MaxTerminalEnv = 256;
    internal const int MaxTerminalTextChars = 32 * 1024;

    /// <summary>
    /// <c>terminal/create</c>: validated, then passed through the permission flow unless the user
    /// already approved this command as the agent's own tool call (<see cref="AcpTerminalGrants"/>),
    /// then started by the host. Answers with the terminal id at once; the command runs on.
    /// </summary>
    private async Task<object?> CreateTerminalAsync(AcpSession session, JsonElement? prm)
    {
        var spec = ReadTerminalSpec(session, prm);
        var line = AcpTerminalCommandLine.Display(spec.Command, spec.Args);

        if (!session.TerminalGrants.TryConsume(spec, session.Cwd, UtcNow()))
        {
            // The same flow as the agent's own requests: the chat's prompt, its level, its release on
            // Stop and close. A terminal is never a way to run a command nobody approved.
            var answer = await HandlePermissionRequestAsync(session, TerminalPermissionRequest(session, spec)).ConfigureAwait(false);
            if (AcpTerminalCommandLine.SelectedOption(answer) != TerminalAllowOption)
                throw new AcpUserFacingException($"The user did not allow running '{line}'.",
                    logMessage: $"the user did not allow running {CommandLog.Name(spec.Command, spec.Args)}");
        }

        var terminalId = await Terminals!.CreateAsync(session.Id, spec, CancellationToken.None).ConfigureAwait(false);
        // The chat ended while the command was starting: its terminals were released before this one
        // existed, and nothing else would ever end it.
        if (!_sessions.TryGetValue(session.Id, out var live) || !ReferenceEquals(live, session))
        {
            await Terminals.ReleaseAllAsync(session.Id).ConfigureAwait(false);
            throw new AcpUserFacingException("The session has ended.");
        }
        return new { terminalId };
    }

    internal const string TerminalAllowOption = "allow";
    internal const string TerminalRejectOption = "reject";

    /// <summary>The permission request a <c>terminal/create</c> nobody approved is asked as: run this command, here.</summary>
    private static JsonElement TerminalPermissionRequest(AcpSession session, AcpTerminalSpec spec)
        => JsonSerializer.SerializeToElement(new
        {
            sessionId = session.AcpSessionId,
            toolCall = new
            {
                toolCallId = "terminal-" + Guid.NewGuid().ToString("N"),
                // The prompt shows the title alone, so the folder and the environment are in it.
                title = AcpTerminalCommandLine.Question(spec, session.Cwd),
                kind = "execute",
                status = "pending",
                rawInput = new { command = spec.Command, args = spec.Args, cwd = spec.Cwd, env = spec.Env },
                locations = new[] { new { path = spec.Cwd } },
            },
            options = new object[]
            {
                new { optionId = TerminalAllowOption, name = "Run it", kind = "allow_once" },
                new { optionId = TerminalRejectOption, name = "Don't run", kind = "reject_once" },
            },
        });

    /// <summary>Reads and bounds a <c>terminal/create</c>'s parameters; a request out of bounds is refused, not trimmed.</summary>
    internal static AcpTerminalSpec ReadTerminalSpec(string sessionCwd, JsonElement? prm)
    {
        if (prm is not { ValueKind: JsonValueKind.Object } p)
            throw new AcpUserFacingException("terminal/create needs parameters.");

        var command = GetString(p, "command");
        if (string.IsNullOrWhiteSpace(command) || command.Length > MaxTerminalTextChars || command.Contains('\0'))
            throw new AcpUserFacingException("terminal/create needs a command.");

        var args = new List<string>();
        if (p.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in argsEl.EnumerateArray())
            {
                if (args.Count >= MaxTerminalArgs)
                    throw new AcpUserFacingException($"terminal/create accepts at most {MaxTerminalArgs} arguments.");
                if (a.ValueKind != JsonValueKind.String || a.GetString() is not { } s || s.Length > MaxTerminalTextChars || s.Contains('\0'))
                    throw new AcpUserFacingException("terminal/create arguments must be strings.");
                args.Add(s);
            }
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (p.TryGetProperty("env", out var envEl) && envEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in envEl.EnumerateArray())
            {
                if (env.Count >= MaxTerminalEnv)
                    throw new AcpUserFacingException($"terminal/create accepts at most {MaxTerminalEnv} environment variables.");
                var name = GetString(e, "name");
                var value = GetString(e, "value");
                if (string.IsNullOrEmpty(name) || name.Length > 256 || name.Contains('=') || name.Contains('\0')
                    || value is null || value.Length > MaxTerminalTextChars || value.Contains('\0'))
                    throw new AcpUserFacingException("terminal/create environment variables need a name and a value.");
                env[name] = value;
            }
        }

        var cwd = GetString(p, "cwd");
        if (string.IsNullOrEmpty(cwd)) cwd = sessionCwd;
        else if (!Path.IsPathRooted(cwd))
            throw new AcpUserFacingException("terminal/create needs an absolute cwd.");
        if (!Directory.Exists(cwd))
            throw new AcpUserFacingException($"The directory '{cwd}' does not exist on this host.");

        long? limit = p.TryGetProperty("outputByteLimit", out var limitEl) && limitEl.ValueKind == JsonValueKind.Number
            && limitEl.TryGetInt64(out var l) ? l : null;

        return new AcpTerminalSpec(command, args, env, cwd, AcpTerminalOutputBuffer.ResolveLimit(limit));
    }

    private static AcpTerminalSpec ReadTerminalSpec(AcpSession session, JsonElement? prm) => ReadTerminalSpec(session.Cwd, prm);

    private static string RequireTerminalId(JsonElement? prm)
        => GetString(prm, "terminalId") is { Length: > 0 } id ? id : throw new AcpUserFacingException("Missing terminalId.");

    private async Task<object?> HandlePermissionRequestAsync(AcpSession session, JsonElement? prm)
    {
        var requestId = Guid.NewGuid().ToString();

        // At Accept edits or Allow all, BeagleTerm answers for the user — with the agent's allow-once option, and a
        // record of it (PermissionAutoAnswered) in place of the prompt. Nothing is held: the agent goes straight on.
        var level = session.Permission;
        var (decided, verdict) = await DecideAsync(session, level, requestId, prm).ConfigureAwait(false);
        // Changed while the review ran: the level as it is now is the one that counts.
        if (session.Permission is var now && now != level) (decided, verdict) = await DecideAsync(session, level = now, requestId, prm).ConfigureAwait(false);
        if (decided is { } choice)
        {
            session.NoteGranted(prm);
            PermissionAutoAnswered?.Invoke(session.Id, AcpAutoApproval.For(requestId, prm, choice, level) with { Reason = verdict?.Reason, Subject = verdict?.Subject });
            return AutoOutcome(verdict is not null, choice.OptionId);
        }

        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.PendingPermissions[requestId] = tcs;
        // Kept so a later level change can answer it (SetPermissionAsync).
        if (prm is { ValueKind: JsonValueKind.Object } held) session.PendingRequests[requestId] = held.Clone();

        var optionsJson = prm is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("options", out var opts) ? opts.GetRawText() : "[]";
        var toolCallJson = prm is { ValueKind: JsonValueKind.Object } p2 && p2.TryGetProperty("toolCall", out var tc) ? ToolCallJson(tc) : "null";

        // Forward to the frontend as opaque JSON so the dialog can render options + tool.
        var payload = $"{{\"requestId\":{JsonSerializer.Serialize(requestId)},\"options\":{optionsJson},\"toolCall\":{toolCallJson}{ReviewJson(verdict, level, prm)}}}";
        PermissionRequested?.Invoke(session.Id, payload);

        var answer = await tcs.Task.ConfigureAwait(false);
        if (AllowedBy(prm, answer)) session.NoteGranted(prm);
        return answer;
    }

    /// <summary>The call as the agent sent it, titled with its command where the agent's title leaves that out.</summary>
    private static string ToolCallJson(JsonElement call)
    {
        if (call.ValueKind != JsonValueKind.Object || Agents.Turns.AcpTurnMapper.TitleWithCommand(call) is not { } told) return call.GetRawText();
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartObject();
            json.WriteString("title", told);
            foreach (var field in call.EnumerateObject())
                if (field.Name != "title") field.WriteTo(json);
            json.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static string ReviewJson(ReviewVerdict? v, AcpPermissionLevel level, JsonElement? request) => v is null ? "" : ",\"review\":" + JsonSerializer.Serialize(new
    {
        // Only a review has a reason. Allowed, but the agent's options say nothing that reads as one allow.
        reason = level != AcpPermissionLevel.Review ? null : v.Allow ? "the agent offers no plain Allow to answer with" : v.Reason,
        risky = v.Kind == ReviewAskKind.Risky, subject = v.Subject,
        // "Always" is an allow given ahead: not for what only the user decides, each time.
        canRemember = v.Fingerprint is not null && request is { } r && AcpPermissionPolicy.AllowOnceOption(r) is not null,
    });

    /// <summary>Whether <paramref name="answer"/> chose one of the request's allow options.</summary>
    private static bool AllowedBy(JsonElement? prm, object? answer)
    {
        var chosen = JsonSerializer.SerializeToElement(answer);
        if (chosen.ValueKind != JsonValueKind.Object || !chosen.TryGetProperty("outcome", out var o) || GetString(o, "optionId") is not { } id) return false;
        return prm is { } p && p.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array
            && options.EnumerateArray().Any(x => GetString(x, "optionId") == id && GetString(x, "kind") is "allow_once" or "allow_always");
    }

    /// <summary>
    /// A file the agent has BeagleTerm read or write for it (<c>fs/*</c>). No permission request announces one, and
    /// BeagleTerm itself would carry it out, so a level's promise has to hold here too — unless the user or the level has
    /// just allowed that file, which is how an agent that does ask goes about the same edit. At Review it is reviewed; at
    /// Ask and Accept edits an ordinary file of the project passes (the agent asks about those itself, or is in a mode
    /// that need not) and anything else is put to the user.
    /// </summary>
    private async Task GateFileAsync(AcpSession session, string path, bool write)
    {
        if (session.Permission == AcpPermissionLevel.AllowAll || session.TakeGranted(path)) return;
        if (session.Permission == AcpPermissionLevel.Review)
        {
            var verdict = await ReviewAsync(session, new ReviewRequest
            {
                Action = write ? ReviewAction.Edit : ReviewAction.Read, Cwd = session.Cwd, Paths = [path],
            }).ConfigureAwait(false);
            if (verdict.Allow) return;
        }
        else
        {
            var paths = new ReviewPaths(session.Cwd, OperatingSystem.IsWindows() ? ReviewShell.Windows : ReviewShell.Posix);
            if ((write ? paths.WriteProblem(path, session.Cwd) : paths.ReadProblem(path, session.Cwd)) is null) return;
        }
        var request = JsonSerializer.SerializeToElement(new
        {
            options = new[] { new { optionId = "allow", name = "Allow", kind = "allow_once" }, new { optionId = "reject", name = "Reject", kind = "reject_once" } },
            toolCall = new { toolCallId = "", title = (write ? "Write " : "Read ") + path, kind = write ? "edit" : "read", locations = new[] { new { path } } },
        });
        var answer = await HandlePermissionRequestAsync(session, request).ConfigureAwait(false);
        session.TakeGranted(path);
        if (!AllowedBy(request, answer)) throw new UnauthorizedAccessException("The user did not allow this file");
    }

    /// <summary>
    /// An agent's question in the middle of a turn. Held among the pending permissions so it is
    /// journaled, restated on attach, released by Stop and owned like one (see <see cref="AcpQuestions"/>).
    /// </summary>
    private Task<object?> HandleQuestionAsync(AcpSession session, JsonElement? prm)
    {
        var requestId = Guid.NewGuid().ToString();
        var (payload, immediate) = AcpQuestions.Prepare(requestId, prm);
        if (payload is null)
        {
            _logger?.Invoke($"[ACP] declined a question the chat cannot show for {session.Id}");
            return Task.FromResult(immediate);
        }

        return HoldAsync(session, new AcpAsk(payload, (_, cancelled, answer) => AcpQuestions.Reply(answer, cancelled)));
    }

    /// <summary>Cursor's plan or questions. Whatever goes wrong here is no answer: Cursor takes an error as consent to its plan.</summary>
    private async Task<object?> HandleCursorRequestAsync(AcpSession session, string method, JsonElement? prm)
    {
        try
        {
            var requestId = Guid.NewGuid().ToString();
            if (method == AcpCursorRequests.AskQuestion)
                return AcpCursorRequests.Questions(requestId, prm) is { } questions
                    ? await HoldAsync(session, questions).ConfigureAwait(false) : AcpCursorRequests.Skipped;
            if (AcpCursorRequests.Plan(requestId, prm) is not { } plan) return AcpCursorRequests.NotShown;
            // The plan itself, ahead of the question about it. It is the agent's text like any other: in the record, and on the phone.
            DeltaReceived?.Invoke(session.Id, $"\n\n{plan.Text}\n\n");
            return await HoldAsync(session, plan.Ask).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.Invoke($"[ACP] {session.Id}: {method} could not be shown: {ex.GetType().Name}");
            return AcpCursorRequests.NotShown;
        }
    }

    /// <summary>Shows what only the user answers, and waits. No permission level looks at it: it is not in <c>PendingRequests</c>.</summary>
    private Task<object?> HoldAsync(AcpSession session, AcpAsk ask)
    {
        using var payload = JsonDocument.Parse(ask.ChatPayload);
        var requestId = payload.RootElement.GetProperty("requestId").GetString()!;
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Asks[requestId] = ask;
        session.PendingPermissions[requestId] = tcs;
        PermissionRequested?.Invoke(session.Id, ask.ChatPayload);
        return tcs.Task;
    }

    /// <summary>
    /// Resolves an agent-supplied <c>fs/read_text_file</c> / <c>fs/write_text_file</c> path.
    ///
    /// <para>
    /// An absolute path is returned as-is, deliberately unrestricted: like <c>file.*</c>
    /// (<c>FileRpcHandler.ResolveRemotePath</c>, AGENTS.md security requirement 1), this is a
    /// host-wide capability an agent uses to read/write files it legitimately knows about outside
    /// the session cwd — a path discovered via <c>file.*</c>, or one the user pasted — not a
    /// sandbox. What containment closes is different: a RELATIVE path is resolved against the
    /// session cwd and then verified to still be under it, so a relative <c>"../../etc/passwd"</c>
    /// cannot walk out of the cwd the agent was told it is operating in. An absolute path was never
    /// promised to stay under the cwd in the first place, so there is nothing to contain.
    /// </para>
    /// </summary>
    internal static string ResolvePath(string cwd, string? path)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("Missing path");

        if (Path.IsPathRooted(path))
            return path;

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var resolved = Path.GetFullPath(Path.Combine(root, path));

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        // A filesystem root ("/", "C:\") keeps its trailing separator; don't double it.
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!string.Equals(resolved, root, comparison) &&
            !resolved.StartsWith(prefix, comparison))
        {
            throw new ArgumentException($"Relative path escapes the session cwd: {path}");
        }

        return resolved;
    }

    private static string ExtractText(JsonElement update)
    {
        if (update.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.Object && content.TryGetProperty("text", out var t))
                return t.GetString() ?? "";
            if (content.ValueKind == JsonValueKind.String)
                return content.GetString() ?? "";
        }
        return "";
    }

    private static string? GetString(JsonElement? el, string prop)
        => el is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? GetInt(JsonElement? el, string prop)
        => el is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(prop, out var v)
           && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : null;

    private static string? GetString(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        foreach (var (_, session) in _sessions)
        {
            ReleasePendingPermissions(session, "the service shut down");
            ReleaseTerminals(session.Id);
            session.Connection.Dispose();
        }
        _sessions.Clear();
        await Task.CompletedTask;
    }

    private sealed class AcpSession
    {
        public string Id { get; }
        public AcpConnection Connection { get; }
        public string Cwd { get; }
        public string? AcpSessionId { get; set; }
        /// <summary>The agent advertised <c>loadSession</c> at initialize: its session can be resumed by id.</summary>
        public bool CanLoadSession { get; set; }
        /// <summary>The agent advertised <c>sessionCapabilities.list</c>.</summary>
        public bool CanListSessions { get; set; }
        /// <summary>The agent advertised <c>promptCapabilities.image</c>.</summary>
        public bool TakesPictures { get; set; }
        /// <summary>Files the user attached to a message of this chat: reading one needs no other yes.</summary>
        public ConcurrentDictionary<string, byte> Attached { get; } = new(StringComparer.Ordinal);
        /// <summary>See <see cref="ContextRestoredOf"/>.</summary>
        public bool? ContextRestored { get; set; }
        /// <summary>1 while a session/prompt is outstanding. See <see cref="StartTurn"/>.</summary>
        public int TurnInFlight;
        /// <summary>1 once <see cref="Abort"/> asked the running turn to cancel; reset when a turn begins.</summary>
        public int CancelRequested;
        /// <summary>A cancel is either seen before the prompt goes to the agent or sent after it.</summary>
        public readonly Lock PromptGate = new();
        /// <summary>The daemon's count of this session's turns (B11).</summary>
        public AgentTurnState Turns { get; } = new();
        /// <summary>Agent settings as last reported by the agent (session/new, then updates).</summary>
        public IReadOnlyList<AcpConfigOption> ConfigOptions { get; set; } = [];
        /// <summary>What the agent said at initialize about how to authenticate.</summary>
        public IReadOnlyList<AcpAuthMethod> AuthMethods { get; set; } = [];
        public IReadOnlyList<string> McpOffered { get; set; } = [];
        public IReadOnlyList<AcpMcpWithheld> McpWithheld { get; set; } = [];
        /// <summary>The registry's agent this session runs, if any, and the program launched — for the sign-in card.</summary>
        public AcpAgentDefinition? Agent { get; init; }
        public string? Command { get; init; }
        /// <summary>What the chat names as acting unasked whatever the agent's mode; null when nothing does (<see cref="OpencodeRules"/>).</summary>
        public string? ActsUnasked { get; init; }
        public readonly Lock SettingsGate = new();
        /// <summary>How many settings were sent, and which of them the last full list answered.</summary>
        public int SettingsSent;
        public int SettingsTold;
        /// <summary>Set while the agent is signed out (D9). A signed-out session takes no prompts.</summary>
        public AcpSignInRequired? SignIn { get; set; }

        /// <summary>A turn of this session ended well, so there is a conversation to come back to.</summary>
        public bool Answered { get; set; }
        public ConcurrentDictionary<string, TaskCompletionSource<object?>> PendingPermissions { get; } = new();
        /// <summary>Which of <see cref="PendingPermissions"/> only the user answers, with the reply for each answer: questions and plans.</summary>
        public ConcurrentDictionary<string, AcpAsk> Asks { get; } = new();
        /// <summary>The <c>session/request_permission</c> params of each held permission prompt (not questions).</summary>
        public ConcurrentDictionary<string, JsonElement> PendingRequests { get; } = new();
        /// <summary>The chat's permission level; read by the agent's reader thread, set by a client's request.</summary>
        public AcpPermissionLevel Permission
        {
            get => (AcpPermissionLevel)Volatile.Read(ref _permission);
            set => Volatile.Write(ref _permission, (int)value);
        }
        private int _permission;
        /// <summary>The agent's approved execute tool calls, covering the terminals that run them.</summary>
        public AcpTerminalGrants TerminalGrants { get; } = new();

        private const int MaxEdited = 2000, MaxReviews = 200;

        /// <summary>Files the agent was seen to change in this chat, asked or not.</summary>
        public ConcurrentDictionary<string, byte> Edited { get; } = new();
        public bool EditedTooMany { get; private set; }
        public void NoteEdited(string path)
        {
            if (path.Length is 0 or > 4096) return;
            if (Edited.Count >= MaxEdited && !Edited.ContainsKey(path)) { EditedTooMany = true; return; }
            Edited[path] = 0;
        }

        /// <summary>The latest reviews, by request id: what a standing answer is made from.</summary>
        public ConcurrentDictionary<string, ReviewVerdict> Reviews { get; } = new();
        private readonly ConcurrentQueue<string> _reviewOrder = new();
        public void KeepReview(string requestId, ReviewVerdict verdict)
        {
            if (!Reviews.ContainsKey(requestId)) _reviewOrder.Enqueue(requestId);
            Reviews[requestId] = verdict;
            while (_reviewOrder.Count > MaxReviews && _reviewOrder.TryDequeue(out var old)) Reviews.TryRemove(old, out _);
        }

        /// <summary>Files an answered request allowed, each good for the one file call that carries it out.</summary>
        private readonly ConcurrentDictionary<string, byte> _granted = new();
        public void NoteGranted(JsonElement? prm)
        {
            if (Permission == AcpPermissionLevel.AllowAll) return;
            if (_granted.Count > MaxEdited) _granted.Clear();
            var request = AcpReviewAdapter.From(prm, Cwd);
            foreach (var p in request.Paths)
            {
                // Noted now, not when the edit lands: a command asked about beside it would run the changed file.
                if (request.Action is ReviewAction.Edit or ReviewAction.Move or ReviewAction.Delete) NoteEdited(p);
                _granted[Path.IsPathRooted(p) ? p : Path.Combine(Cwd, p)] = 0;
            }
        }
        public bool TakeGranted(string path) => _granted.TryRemove(path, out _);

        public AcpSession(string id, AcpConnection connection, string cwd)
        {
            Id = id;
            Connection = connection;
            Cwd = cwd;
        }
    }
}
