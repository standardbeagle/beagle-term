namespace BeagleTerm.SessionServer;

/// <summary>What is kept of the process on file: a chat's transcript, and how to resume its conversation.</summary>
internal sealed partial class ManagedProcess
{
    /// <summary>
    /// A prompt of the user's goes into the chat's record, ahead of its answer. Claude's CLI does not repeat what it was told, so a
    /// window that opened the chat again had its answers and none of the user's words.
    /// </summary>
    internal void RecordPrompt(string text)
    {
        if (_turns is not null) Saved = _pump.AppendOwnLine(ClaudeTerminalToChat.PromptLine(text, DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// Completes when what the user said last in this chat, a prompt or an answer, is in its record on file; faults when it could not
    /// be written. Nobody tells the user it was sent before this.
    /// </summary>
    internal Task Saved { get => Volatile.Read(ref _saved); private set => Volatile.Write(ref _saved, value); }
    private Task _saved = Task.CompletedTask;

    /// <summary>
    /// What the user answered Claude (<see cref="ClaudeTerminalToChat.AnswerIn"/>) goes into the record behind the question. Claude's
    /// CLI does not repeat it either.
    /// </summary>
    private void RecordAnswer(ReadOnlySpan<byte> input)
    {
        if (ClaudeTerminalToChat.AnswerIn(input, DateTimeOffset.UtcNow) is { } line) Saved = _pump.AppendOwnLine(line);
    }

    internal const string TranscriptKind = ChatRecord.ClaudeKind;

    /// <summary>The record the ring is mirrored into. Pipes processes only.</summary>
    private ChatRecord? _record;

    /// <summary>
    /// Mirrors every chunk this process emits into <paramref name="store"/> under its own id, as
    /// the same base64 lines the ring holds. A restarted daemon cannot reattach the process, but
    /// it can hand the stream back through <c>process.transcript</c>, which is what lets a
    /// /claude conversation be read after the CLI that produced it is gone.
    /// <paramref name="continued"/>: the same chat started again under its own id
    /// (docs/design/chat-threads.md §4.3). The file keeps what it holds, and mirroring starts only once
    /// <see cref="ContinuePipeTranscript"/> has put those same lines into the ring.
    /// </summary>
    internal void BindTranscriptPersistence(TranscriptStore store, TranscriptHeader header, bool continued = false)
    {
        if (_pump.HasScreen) throw new InvalidOperationException("Only a pipes process persists its ring");
        var record = ChatRecord.OfClaude(store, Model.Id);
        if (continued) record.Continue(header, []);
        else record.Begin(header);
        _record = record;
        // Where this process's stream begins in the file, which may hold an earlier one's.
        if (_connection is PtyHost.HostPtyConnection) _streamMarked = record.MarkAsync(0);
        if (!continued) _pump.Stored = MirrorToTranscript;
    }

    /// <summary>Before the first read: this chat goes on from <paramref name="from"/>'s record (<see cref="ChatRecord.CarryAsync"/>).</summary>
    internal Task<string?> CarryRecordAsync(string from) => _record?.CarryAsync(from) ?? Task.FromResult<string?>(null);

    /// <summary>The first mark of this process's stream on its way into the transcript. Until it is there no crash note names the chat.</summary>
    private Task _streamMarked = Task.CompletedTask;

    /// <summary>
    /// One stored chunk into the transcript as a base64 line. Enqueue only — the store's writer
    /// does the I/O, so a slow disk never stalls the ring. Fed with what the RING kept, never the
    /// read buffer: the ring's copy has had the daemon's leased secrets replaced.
    /// </summary>
    private void MirrorToTranscript(ReadOnlySpan<byte> bytes, long? through, TaskCompletionSource? saved)
    {
        if (_record is { } record) record.AppendOutput(bytes, through, saved);
        else saved?.TrySetResult();
    }

    /// <summary>
    /// A <c>/claude</c> chat coming back from a terminal (D8): the conversation so far — the previous chat process's
    /// stream — goes into this process's ring and transcript ahead of anything its CLI writes, so an attach replays the
    /// whole chat from the top, as for any pipes chat. Before <see cref="AttachAndStartReading"/>; nothing a seeded
    /// chunk says reaches the turn count, the init reader or the queue's facts (only the read loop feeds those).
    /// </summary>
    internal void SeedPipeTranscript(IEnumerable<byte[]> chunks)
    {
        if (_pump.HasScreen) throw new InvalidOperationException("Only a pipes process has a line-protocol transcript");
        if (_readTask is not null) throw new InvalidOperationException("Seed before the read loop starts");
        foreach (var chunk in chunks)
            if (chunk.Length > 0) _pump.Append(chunk, chunk.Length);
    }

    /// <summary>
    /// The seed of a chat started again under its own id: its transcript already holds these lines, so they go into the
    /// ring alone, and what the CLI writes from here is mirrored after them.
    /// </summary>
    internal void ContinuePipeTranscript(IEnumerable<byte[]> chunks)
    {
        SeedPipeTranscript(chunks);
        _pump.Stored = MirrorToTranscript;
    }

    /// <summary>
    /// The daemon ended this process, or is starting it again, to bring its conversation back later: its exit is not
    /// the end of the program, so its resume record stays (<see cref="ReportExitOnce"/>).
    /// </summary>
    internal bool KeepsResumeOnExit
    {
        get => Volatile.Read(ref _keepsResumeOnExit);
        set => Volatile.Write(ref _keepsResumeOnExit, value);
    }
    private bool _keepsResumeOnExit;

    /// <summary>
    /// This terminal's OSC 7577 state (<see cref="ProgramResumeTracker"/>): PTY processes on a host that
    /// can verify owners only. Its record is forgotten when the user ends the terminal (the transcript
    /// deletes below, which every user-initiated end runs) or the terminal exits on its own
    /// (<see cref="ReportExitOnce"/>), and KEPT when the daemon lets it go (<see cref="Dispose"/>) —
    /// what a restart keeps is the record, never the process.
    /// </summary>
    private ProgramResumeTracker? _resume;

    /// <summary>Binds the tracker whose token this process was spawned with; its root is this process.</summary>
    internal void BindResume(ProgramResumeTracker tracker)
    {
        _resume = tracker;
        if (Model.Pid is { } pid) tracker.SetRoot(pid);
    }

    private ClaudeInitScanner? _claudeInit;
    // What BindClaudeResume was given, so a live upgrade can bind the same record on the next daemon.
    private string[]? _claudeArgv;
    private string? _claudeCwd;

    /// <summary>
    /// A <c>/claude</c> pipes chat's resume record, synthesised by the daemon: the CLI writes its
    /// conversation id in its first stream-json line (<c>system/init</c>), and the record is the same
    /// argv — stream-json protocol, the user's flags — with <c>--resume &lt;id&gt;</c>
    /// (<see cref="ClaudeResumeArgv"/>), in the directory it was started in. The chat restarts from it like
    /// every other surface restarts from its record. Lifecycle is the tracker's: forgotten when the user
    /// closes the chat, after a grace when the CLI exits on its own, kept when the daemon goes down.
    /// </summary>
    internal void BindClaudeResume(ProgramResumeTracker tracker, IReadOnlyList<string> spawnArgv, string? cwd)
    {
        _resume = tracker;
        var argv = spawnArgv.ToArray();
        _claudeArgv = argv;
        _claudeCwd = cwd;
        _claudeInit = new ClaudeInitScanner(id =>
        {
            if (ClaudeResumeArgv.Build(argv, id, keepPrint: true) is { } resume)
                tracker.Synthesize(new ResumeCommand(resume, cwd));
        });
    }

    /// <summary>The resume command this terminal's programs have recorded, or null: what names its conversation.</summary>
    internal ResumeCommand? CurrentResume => _resume?.Current;

    /// <summary>
    /// The conversation the daemon found for this terminal's agent, where no program reported one. Not kept where
    /// nothing is (no transcript store).
    /// </summary>
    internal void RecordResume(ResumeCommand command) => _resume?.Synthesize(command);

    /// <summary>The process that reported <see cref="CurrentResume"/> (verified by the tracker), or null when none did.</summary>
    internal ProcIdentity? CurrentResumeOwner => _resume?.CurrentOwner;

    /// <summary>What a program of this terminal reported of itself, with its pid, or null when none did.</summary>
    internal (int Pid, IReadOnlyList<string> Argv)? ReportedResume => _resume?.Reported;

    /// <summary>
    /// The name someone chose for this terminal (<c>process.rename</c>), or null. The first thing
    /// <see cref="TerminalNaming"/> reads; handed over in a live upgrade.
    /// </summary>
    internal string? GivenName
    {
        get => Volatile.Read(ref _givenName);
        set => Volatile.Write(ref _givenName, string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }
    private string? _givenName;

    /// <summary>Test seam: the resume command this terminal's programs have recorded.</summary>
    internal ResumeCommand? ResumeCommandForTest => _resume?.Current;

    /// <summary>Drops the persisted stream — the user closed the chat, so there is nothing to come back to.</summary>
    internal void DeleteTranscript()
    {
        _resume?.Forget();
        _record?.Delete();
        _record = null;
    }

    /// <summary>
    /// <see cref="DeleteTranscript"/> that completes when the file is gone and throws if it could
    /// not be removed. The record is kept on failure, so a retry can still delete it.
    /// </summary>
    internal async Task DeleteTranscriptAsync(CancellationToken ct)
    {
        _resume?.Forget();
        if (_record is not { } record) return;
        await record.DeleteAsync(ct);
        _record = null;
    }
}
