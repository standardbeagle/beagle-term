using System.Text;
using BeagleTerm.SessionServer.WindowsShells;
using BeagleTerm.Sessions;

namespace BeagleTerm.SessionServer;

/// <summary>What is typed into the process: input and answers, the user's draft, and keys the program never read.</summary>
internal sealed partial class ManagedProcess
{
    private readonly object _inputWriteLock = new();

    /// <summary>
    /// Writes input. <paramref name="fromUser"/>: it came from the user's window, so it feeds the
    /// user's <see cref="Draft"/>; anything else (an agent, a typed message) can only end one.
    /// <paramref name="typist"/>: the terminal block of the window that typed it, which gets back what the program never
    /// read (<see cref="Unread"/>); null for anyone else.
    /// Null when all of it was written; otherwise what was not (<see cref="InputOutcome.ProgramStopped"/>).
    /// </summary>
    /// <param name="answers">The question this answers, when it is a window's automatic reply. Only the first reply to it is written.</param>
    /// <param name="meant">The only place it may be typed into (<see cref="TypingPlace"/>), for a key that waited. Asked again here,
    /// with the terminal's input held: what was in front, or asked, when the key was let through may be over.</param>
    /// <param name="fromDevice">The user typed it on a paired device: not a line of the window's, and still theirs (<see cref="PromptHold"/>).</param>
    internal InputOutcome? WriteInput(string base64Data, bool fromUser = false, string? typist = null, AnswerName? answers = null, string? meant = null, bool fromDevice = false)
    {
        if (answers is not { } name)
        {
            if (meant is null || typist is null) return WriteInputUnless(null, base64Data, fromUser, typist, fromDevice: fromDevice);
            long? began = null;
            while (true)
            {
                var outcome = WriteInputUnless(() => IsStillAt(meant, typist) ? null : InputOutcome.Refused(InputRefusalCodes.TypedElsewhere), base64Data, fromUser, typist, fromDevice: fromDevice);
                if (outcome is not { Reason: InputOutcome.DraftPresent }) return outcome;
                // Another input is under way, and what it leaves the program asking is known in a moment.
                // Counted from here: the wait for the terminal's input to be free is not part of it.
                began ??= System.Diagnostics.Stopwatch.GetTimestamp();
                var left = OtherInputWait - System.Diagnostics.Stopwatch.GetElapsedTime(began.Value);
                if (left <= TimeSpan.Zero || !SpinWait.SpinUntil(() => Volatile.Read(ref _inputsUnderWay) == 0, left))
                    return InputOutcome.Refused(InputRefusalCodes.TypedElsewhere);
            }
        }
        lock (_answeredQuestions)
        {
            if (!_answeredQuestions.Take(name)) return null;
        }
        if (_pump.ReplyTo(name) is not { } reply) return null; // the daemon has answered it (TerminalQuestions)
        if (reply != name.Text) base64Data = Convert.ToBase64String(Encoding.ASCII.GetBytes(reply));
        var written = false;
        try
        {
            var outcome = WriteInputUnless(null, base64Data, fromUser, typist, named: true);
            written = outcome is null;
            return outcome;
        }
        finally
        {
            if (!written) lock (_answeredQuestions) _answeredQuestions.GiveBack(name);
        }
    }

    /// <summary>How long a key that waited lets another input finish before its user is asked where it goes.</summary>
    internal TimeSpan OtherInputWait { get; set; } = TimeSpan.FromSeconds(1);

    private readonly AnsweredQuestions _answeredQuestions = new();

    /// <summary>The questions so far, and who has typed how many answering keys since the last one began (<see cref="TypingPlace"/>).</summary>
    private readonly Dictionary<string, long> _answeredBy = new(StringComparer.Ordinal);
    private long _asks, _answered;

    /// <param name="asked">Whether a question was in force before they were written; its program may have read them since.</param>
    private void ObserveKeys(ReadOnlySpan<byte> bytes, bool fromUser, string? typist, bool asked)
    {
        lock (_answeredBy)
        {
            var before = Draft.AnswerSeq;
            if (fromUser) Draft.ObserveUser(bytes);
            else Draft.ObserveOther(bytes);
            var answers = Draft.AnswerSeq - before;
            var own = typist is null ? 0 : _answeredBy.GetValueOrDefault(typist);
            // Nothing was asked, and it was not they who ended the last question: these are for the program that goes on.
            var towards = asked || _handedState == ActivityClassifier.NeedsInput || (own > 0 && own == _answered);
            _answered += answers;
            if (typist is null || answers == 0 || !towards) return;
            // Forgotten, a block's own keys count as another's: it is asked, and nothing goes astray.
            if (_answeredBy.Count >= TypedKeys.MaxTypists && !_answeredBy.ContainsKey(typist)) _answeredBy.Clear();
            _answeredBy[typist] = own + answers;
        }
    }

    /// <summary>
    /// The question <paramref name="typist"/> is typing at, another one once anybody else has answered it. It stays theirs when
    /// their own keys end it: they arrive in order, and the rest of a word belongs with its first letter. The count is mixed, or it
    /// would tell how long somebody's password was.
    /// </summary>
    private string AsksNow(string? typist)
    {
        lock (_answeredBy)
        {
            var asks = _handedState == ActivityClassifier.NeedsInput;
            if (typist is null) return asks ? "asks" : "runs";
            var own = _answeredBy.GetValueOrDefault(typist);
            return asks || (_asks > 0 && own > 0 && own == _answered) ? $"asks{HashCode.Combine(_asks, _answered - own):x}" : "runs";
        }
    }

    /// <summary>Inputs between their first byte and the <see cref="Draft"/> knowing of them.</summary>
    private int _inputsUnderWay;

    /// <summary>
    /// Writes the line unless <paramref name="refuse"/> says no. It is asked where nothing can be typed between its answer
    /// and the write, and not while another input is under way: what that one leaves in the terminal is not known yet.
    /// </summary>
    internal InputOutcome? WriteInputUnless(Func<InputOutcome?> refuse, string base64Data) => WriteInputUnless(refuse, base64Data, false, null);

    private InputOutcome? WriteInputUnless(Func<InputOutcome?>? refuse, string base64Data, bool fromUser, string? typist, bool named = false, bool fromDevice = false)
    {
        Interlocked.Increment(ref _inputsUnderWay);
        try { return WriteCounted(refuse, base64Data, fromUser, typist, named, fromDevice); }
        finally { Interlocked.Decrement(ref _inputsUnderWay); }
    }

    private InputOutcome? WriteCounted(Func<InputOutcome?>? refuse, string base64Data, bool fromUser, string? typist, bool named, bool fromDevice)
    {
        byte[] bytes;
        try { bytes = DecodeInput(base64Data); }
        catch (InvalidOperationException) when (typist is not null && Model.State == ProcessModelState.Exited)
        {
            RefuseTyping(typist, base64Data);
            throw;
        }
        if (!named) _pump.NoteTyped(bytes);
        // What was in force before the key: a question the program asks in reply to it is a new one, and stays.
        var (reported, records) = ReportedNow();
        var asked = HandedState == ActivityClassifier.NeedsInput;
        var at = StatusClock.GetUtcNow().UtcDateTime;
        if (WriteBytes(bytes, out var written, typist, refuse) is { } refused) return refused;
        // A key a stopped program never got answered nothing and cleared no line. Pressing it was still an act.
        if (written.Length < bytes.Length && _pump.HasScreen) Draft.ObserveThrownAway(fromUser);
        if (written.Length == 0 && bytes.Length > 0) return InputOutcome.Refused(InputOutcome.ProgramStopped);
        var partly = written.Length < bytes.Length ? new InputOutcome(true) { SignalKeysDropped = true } : null;
        bytes = written;
        // Before the keys are counted: counted first, a reading in between would see the question answered, then asked again.
        var waits = WaitsUnread();
        if (!_pump.HasScreen)
        {
            // No screen, so no keys to tell apart: whatever is written answers.
            SettleReported(reported, records, answered: true, waits ? at : null);
            return partly;
        }
        var (answers, interrupts, sent) = (Draft.AnswerSeq, Draft.InterruptSeq, Draft.SentSeq);
        if (!fromUser)
        {
            ObserveKeys(bytes, fromUser: false, typist, asked);
            if (Draft.InterruptSeq != interrupts) _pump.StopWaitingForBacklog();
            NoteTypedAtPrompt(byUser: fromDevice, answers, sent, asked);
            SettleReported(reported, records, Draft.AnswerSeq != answers, waits ? at : null);
            return partly;
        }
        var before = Draft.UserInputSeq;
        ObserveKeys(bytes, fromUser: true, typist, asked);
        if (Draft.InterruptSeq != interrupts) _pump.StopWaitingForBacklog();
        NoteTypedAtPrompt(byUser: true, answers, sent, asked);
        SettleReported(reported, records, Draft.AnswerSeq != answers, waits ? at : null);
        if (Draft.UserInputSeq == before || UserTyped is not { } typed) return partly;
        try { typed(this); }
        catch (Exception ex) { ServerLog.Log($"Process {Model.Id} user-typed observer failed: {ex.GetType().Name}"); }
        return partly;
    }

    private string? AppOf(string? record) => _programStatus.Snapshot.FirstOrDefault(v => (v.Record.Id ?? "") == (record ?? ""))?.EffectiveApp;

    private void NoteTypedAtPrompt(bool byUser, long answersBefore, long sentBefore, bool asked)
    {
        // The user's Esc, or a line they have only begun, is no prompt of theirs; anything of another's makes the next one not theirs.
        if (byUser ? Draft.SentSeq == sentBefore : Draft.AnswerSeq == answersBefore) return;
        lock (_activityLock)
            if (!InDialogLocked(asked)) _promptHold.Typed(byUser);
    }

    private ((string, string?, DateTime)? Reported, IReadOnlyList<ProgramStatusView> Records) ReportedNow()
    {
        lock (_activityLock) return (_reported, _programStatus.Snapshot);
    }

    /// <summary>
    /// Input reached the program. A key that can answer (<see cref="UserDraft.AnswerSeq"/>) ends what it had reported
    /// before that key: the RPC report, and a record of a sequence that nothing else ends (<see cref="ProgramStatusProtocol.EndsWhenAnswered"/>).
    /// An OSC 7501 record does not: the program that set it replaces it. Any other input — an arrow that moves the
    /// choice, a focus event, a terminal's reply — leaves the question asked, and so does the redraw it causes.
    /// </summary>
    /// <param name="unreadSince">When the input was written to a stopped program: it answers once the program runs again.</param>
    private void SettleReported((string, string?, DateTime)? reported, IReadOnlyList<ProgramStatusView> records, bool answered, DateTime? unreadSince)
    {
        lock (_activityLock)
        {
            _inputAt = StatusClock.GetUtcNow().UtcDateTime;
            if (!answered) { _movedAt = _inputAt; return; }
            // None unread any more: it was resumed since the write, and has the key.
            if (unreadSince is { } at && _unreadAnswers is { } unread) { _unreadAnswers = unread with { At = at }; return; }
            if (_reported == reported) _reported = null;
            _programStatus.RemoveWhere(rec => ProgramStatusProtocol.EndsWhenAnswered(rec.Source)
                && records.Any(had => ReferenceEquals(had.Record, rec)));
            CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
        }
    }

    /// <summary>Whether what was just written waits in the terminal of a stopped program; if so, no key counted from now on is read.</summary>
    private bool WaitsUnread()
    {
        if (!UnderJobParent) return false;
        lock (_suspendLock)
        {
            if (Model.State == ProcessModelState.Exited || !StoppedProbe(_connection.Pid)) return false;
            lock (_activityLock) _unreadAnswers ??= (Draft.AnswerSeq, null);
        }
        RefreshSuspended();
        return true;
    }

    /// <summary>
    /// The program runs again, so what was typed at it while it was stopped counts as read: it answers what the program had
    /// stated by then. (One that empties its terminal's input as it resumes never sees the key, and nothing here can tell.)
    /// Under _activityLock.
    /// </summary>
    private void ReleaseUnreadLocked()
    {
        if (_unreadAnswers is not { } unread) return;
        _unreadAnswers = null;
        if (unread.At is not { } typed) return;
        if (_reported is { } said && said.At <= typed) _reported = null;
        _programStatus.RemoveWhere(rec => ProgramStatusProtocol.EndsWhenAnswered(rec.Source) && rec.UpdatedAt <= typed);
        CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
    }

    /// <summary>
    /// The user's unfinished line in this terminal, which a typed send waits for
    /// (<see cref="UserDraft"/>). Meaningful only for a process with a screen.
    /// </summary>
    internal UserDraft Draft { get; private set; } = new();

    /// <summary>
    /// The last question on this terminal's screen that a press answered (<c>process.answerPrompt</c>). Kept so that the same
    /// press from a second device is told so, and so that a question which stays up after its answer is not offered again.
    /// A live upgrade hands it over while its question has not left the screen.
    /// </summary>
    internal AnsweredPrompt? AnsweredPrompt { get => Volatile.Read(ref _answeredPrompt); set => Volatile.Write(ref _answeredPrompt, value); }
    private AnsweredPrompt? _answeredPrompt;

    /// <summary>
    /// The arrow a refused press left behind, while nothing shows that the program has read it. No press types anything until it
    /// is gone (<c>process.answerPrompt</c>); a press sets it, holding the terminal's lock for typed input, and
    /// <see cref="ForgetArrow"/> clears it. A live upgrade hands it over.
    /// </summary>
    internal UnseenArrow? UnseenArrow { get => Volatile.Read(ref _unseenArrow); set => Interlocked.Exchange(ref _unseenArrow, value); }
    private UnseenArrow? _unseenArrow;
    /// <summary>The program has read <paramref name="arrow"/>; one typed since stays.</summary>
    internal void ForgetArrow(UnseenArrow arrow) => Interlocked.CompareExchange(ref _unseenArrow, null, arrow);

    /// <summary>Test seam: a draft tracker on a fake clock.</summary>
    internal void UseDraftForTest(UserDraft draft) => Draft = draft;

    /// <summary>The checks that refuse an input before any byte reaches the program.</summary>
    private byte[] DecodeInput(string base64Data)
    {
        // A read-only terminal takes nothing, from anyone (TerminalInputWriter refuses it first).
        if (IsReadOnly) throw new ReadOnlyTerminalException();

        if (Model.State == ProcessModelState.Exited)
            throw new InvalidOperationException("Process has exited");

        try { return Convert.FromBase64String(base64Data); }
        catch (FormatException ex)
        {
            throw new ArgumentException($"Invalid base64 input: {ex.Message}", nameof(base64Data));
        }
    }

    /// <param name="written">What of <paramref name="bytes"/> is for the program: a stopped one gets no signal keys.</param>
    private InputOutcome? WriteBytes(byte[] bytes, out byte[] written, string? typist = null, Func<InputOutcome?>? refuse = null)
    {
        written = bytes;
        // Whoever wrote it, and whatever it looks like: only this daemon's own fixed answer is known to hold nothing of
        // the user's. Before the write, as its echo can end the program and be logged at once.
        if (!ReferenceEquals(bytes, OpeningCursorQuery.Answer)) _screenHoldsMore = true;
        if (UnderJobParent)
        {
            // Under a job-control parent the stop is real; ShelllessSuspend would read the parent as
            // a shell-less leader in a cooked terminal and SIGCONT it — undoing the suspend at once.
            var kept = JobControlParent.WithoutSignalKeys(bytes);
            if (kept.Length != bytes.Length && StoppedProbe(_connection.Pid))
            {
                RefreshSuspended();
                written = bytes = kept;
                if (kept.Length == 0) return null;
            }
            if (bytes.AsSpan().IndexOf(CtrlZ) >= 0) _ = WatchForSuspendAsync();
        }
        else
        {
            ShelllessSuspend.WatchIfSuspendKey(_connection.Pid, bytes, $"Process {Id}");
        }
        lock (_inputWriteLock)
        {
            if (refuse is not null
                && (Volatile.Read(ref _inputsUnderWay) > 1 ? InputOutcome.Refused(InputOutcome.DraftPresent) : refuse()) is { } refused) return refused;
            // Behind the last thing that can refuse it, and ahead of what Claude says to it.
            if (_pump.StampedBy is not null) RecordAnswer(bytes);
            WriteLocked(bytes, typist);
            return null;
        }
    }

    /// <summary>
    /// What was typed here and never read (<see cref="UnreadTyping"/>); null for a pipe and a read-only terminal, which
    /// nobody types into.
    /// </summary>
    internal UnreadTyping? Unread { get; }

    /// <summary>The numbered keys this terminal has taken.</summary>
    internal TypedKeys TypedKeys { get; } = new();

    /// <summary>The terminal block whose current line began at the shell's proven prompt, and has been letters only since.</summary>
    private string? _lineAtPrompt;
    private string? _lineBegunBy;
    /// <summary>Lines that have ended, whoever ended them: a proof begun before the last end is not one.</summary>
    private long _linesEnded;
    private readonly Lock _line = new();

    /// <summary>An Enter ends the line, and any other key that acts may.</summary>
    private void EndLine()
    {
        lock (_line)
        {
            _linesEnded++;
            _lineBegunBy = _lineAtPrompt = null;
        }
    }

    /// <summary>Which of them its program has shown (<see cref="TypedEcho"/>).</summary>
    internal TypedEchoWatch TypedEcho => _typedEcho ?? Interlocked.CompareExchange(ref _typedEcho, new(Id, new Typing(this), StatusClock), null) ?? _typedEcho!;
    private TypedEchoWatch? _typedEcho;

    /// <summary>Test seam: how many typed bytes the program has not read, instead of the kernel's word.</summary>
    internal Func<int?>? UnreadReader { get; set; }

    private sealed class Typing(ManagedProcess process) : ITypedTerminal
    {
        public TypingField? Field() => process.TypingFieldNow();
        public int? Unread() => process.UnreadNow();
        public bool EchoesItself() => UnreadTerminal.Mode(process._connection) is { Visible: true } or { HidesLine: true } || !process.IsRunning;
        public string Shows() => process.TypingShows(process.LineIsProven(process._lineBegunBy));
        public string? Place(string? typist) => process.TypingPlace(typist);
        public Task TellAsync(string notification) =>
            process._pump.Client is { } client ? client.WriteLineAsync(notification, CancellationToken.None) : Task.CompletedTask;
    }

    private int? UnreadNow() => UnreadReader is { } read ? read() : UnreadTerminal.Unread(_connection);

    /// <summary>
    /// The shell is at its prompt, and nothing typed is on its way to it: behind an Enter it has not answered yet, the prompt on
    /// the screen is an old one, and what follows may go to a program that asks for a password.
    /// </summary>
    private bool AtPromptNow() =>
        !TypedEcho.ActsPending && UnreadNow() is 0 && ReadsLineEditor() && ShellPrompt() == ShellPromptState.AtPrompt
        && !RowAboveMentionsSecret();

    /// <summary>
    /// "Enter your token" in the row above, and what looks like a prompt under it: a <c>read -e</c> of the shell's own may draw one.
    /// Not where the shell itself marked its prompt.
    /// </summary>
    private bool RowAboveMentionsSecret() =>
        Volatile.Read(ref _promptMark) != Draft.LineSeq
        && _pump.TryScreenTailAndCursor(2, 2000).Tail?.Split('\n') is { Length: > 1 } rows && ActivityClassifier.MentionsSecret(rows[0]);

    private TypingField? TypingFieldNow() =>
        DetectedAgent is { } agent && _pump.TryTypingField(agent) is { } box ? box
            : ReadsLineEditor() ? _pump.TryTypingField(agent: null) : null;

    /// <summary>Before <paramref name="name"/> is written: whether a line it begins, begins at the shell's own prompt.</summary>
    internal void BeforeTypedKey(TypedName name, ReadOnlySpan<byte> bytes)
    {
        var typist = name.Typist;
        long ended;
        bool begins;
        lock (_line) (ended, begins) = (_linesEnded, _lineBegunBy != typist);
        if (begins)
        {
            var proven = AtPromptNow();
            lock (_line) (_lineBegunBy, _lineAtPrompt) = (typist, proven && ended == _linesEnded ? typist : null);
        }
        // The shell may have read an Enter, and started a program, before the write returns.
        if (bytes.IndexOfAnyInRange((byte)0, (byte)0x1f) >= 0) EndLine();
        TypedEcho.Typed(name, bytes);
    }

    /// <summary>
    /// After it was written: what the terminal shows of what is typed next. <c>shown</c> only while the shell itself is reading a
    /// command line begun at its proven prompt, and has not just left a letter out; <c>box</c> in the message box of an agent whose box BeagleTerm knows, with no word for a
    /// secret near it, once that box has shown a typed letter; <c>other</c> in any other box; <c>hidden</c> while it asks for a secret; else <c>unknown</c>, always so where
    /// the kernel cannot be asked (Windows, macOS). A line that ended may have started anything, a password prompt too.
    /// </summary>
    internal string AfterTypedKey(string typist) => TypingShows(LineIsProven(typist));

    /// <summary>What is typed now goes to the shell's own command line: one begun at its prompt, or the prompt with nothing typed at it.</summary>
    private bool LineIsProven(string? typist)
    {
        string? begunBy, atPrompt;
        lock (_line) (begunBy, atPrompt) = (_lineBegunBy, _lineAtPrompt);
        return begunBy is null ? AtPromptNow() : atPrompt is not null && atPrompt == typist;
    }

    /// <summary>The same with no key typed: at a prompt with nothing on its line, or with the line <paramref name="typist"/> has begun there.</summary>
    internal string TypingShowsNow(string? typist) => TypingShows((typist is not null && LineIsProven(typist)) || AtPromptNow());

    /// <summary>And where.</summary>
    internal TypingPoint? TypingPointNow(string shows) => TypingPoint.Of(shows, TypingFieldNow());

    private string TypingShows(bool atPrompt)
    {
        var mode = UnreadTerminal.Mode(_connection);
        if (mode.HidesLine || ShowsSecretPrompt()) return "hidden";
        // An Enter the program has not answered: what comes next may go to whatever it starts.
        if (TypedEcho.ActsPending || (!TypedEcho.Pending && UnreadNow() > 0)) return "unknown";
        if (atPrompt && ReadsLineEditor() && !TypedEcho.LineHides && TypingFieldNow() is not null) return "shown";
        // An agent's message box: it has shown letters typed before, and no question stands in its place. Any other box may be for a secret.
        var field = TypingFieldNow();
        if (field is { Box: true, Message: false }) return "other";
        if (!mode.Visible && _lastClassified?.State != ActivityClassifier.NeedsInput && TypedEcho.BoxShows(field)) return "box";
        // It shows something else for them: unlike a box that is only half drawn, that takes back the letters already in the window.
        return TypedEcho.BoxDiffers ? "other" : "unknown";
    }

    /// <summary>The kernel's word that the shell is in front with its line editor on.</summary>
    private bool ReadsLineEditor() =>
        ShellTtyReader(ProgramPid ?? 0) is { Readable: true, OwnForeground: true, Canonical: false, Echo: false, MapsEnter: false };

    /// <summary>Test seam: which program is in front, instead of the kernel's word.</summary>
    internal Func<int?>? ForegroundReader { get; set; }

    /// <summary>
    /// What a key typed now would go to: the program in front, and whether it is asking something. Null where that cannot be told.
    /// Keys that waited are typed only into the place they were meant for. For a <paramref name="typist"/> it also says which question.
    /// </summary>
    internal string? TypingPlace(string? typist = null)
    {
        if (!IsRunning || (ForegroundReader is { } read ? read() : _foreground?.Leader()) is not { } leader) return null;
        // As it is reported, not as the screen reads: an agent may state its questions itself.
        var asks = ShowsSecretPrompt() ? "secret" : AsksNow(typist);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{leader}.{asks}");
    }

    /// <summary>
    /// Whether a key meant for <paramref name="meant"/> may be typed now. A question is only reported once it has stood for a moment;
    /// one that is on the screen already keeps the key back too. So does one the screen shows beside a card's open question: that card
    /// has the terminal asking whatever the program draws.
    /// </summary>
    internal bool IsStillAt(string meant, string typist)
    {
        // Nobody has looked since this daemon took the terminal over.
        if (HandedState is null) CurrentActivity(StatusClock.GetUtcNow().UtcDateTime);
        // Read before the place: a question reported in between then changes the place or is found on the screen.
        var reported = HandedState == ActivityClassifier.NeedsInput && !OnlyACardAsks();
        return TypingPlace(typist) == meant && (reported || !AsksUnreported());
    }

    /// <summary>Whether a card's question is open, and the program has stated none of its own.</summary>
    private bool OnlyACardAsks()
    {
        lock (_activityLock)
            return CardAsksLocked(StatusClock.GetUtcNow().UtcDateTime) && !HasStatedAskLocked();
    }

    private bool AsksUnreported()
    {
        if (!_pump.HasScreen) return false;
        lock (_activityLock)
            if (SpokenLocked(_pump.LastOutputAt, settle: false).Verdict?.State == ActivityClassifier.NeedsInput) return true;
        // Outside the lock, as in CurrentActivity.
        var (tail, cursorLine) = _pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead);
        return MatchPrompt(EffectiveProgram(StatusClock.GetUtcNow().UtcDateTime), tail, cursorLine).State == ActivityClassifier.NeedsInput;
    }

    /// <summary>Keys for a program that has ended. What is not base64 is nobody's typing.</summary>
    private void RefuseTyping(string typist, string base64Data)
    {
        var keys = new byte[base64Data.Length];
        if (Convert.TryFromBase64String(base64Data, keys, out var length)) Unread?.Refused(typist, keys[..length]);
    }

    /// <summary>The terminal has been read back (<see cref="CloseTyping"/>): a key written now would be lost.</summary>
    private bool _typingClosed;

    /// <summary>Largest write that a terminal takes whole or not at all, as far as a failure can tell.</summary>
    private const int WholeWrite = 1024;

    private void WriteLocked(byte[] bytes, string? typist)
    {
        // What a terminal says by itself ends no line. A window's numbered key has ended its own already (BeforeTypedKey).
        var acts = TypedEchoWatch.Acts(bytes);
        if (acts) EndLine();
        if (typist is null) _typedEcho?.TypedByAnother(acts);
        if (_typingClosed)
        {
            if (typist is not null) Unread?.Refused(typist, bytes);
            throw new InvalidOperationException("Process has exited");
        }
        if (Unread is not { } unread)
        {
            _connection.WriterStream.Write(bytes);
            _connection.WriterStream.Flush();
            return;
        }

        // Read on both sides of the write: a program that hides its input is caught whichever way the two fall.
        var before = typist is null ? TypingMode.Unknown : UnreadTerminal.Mode(_connection);
        var visible = before.Visible && !HidesTyping(1);
        var write = unread.Writing(visible ? typist : null, bytes, before);
        try
        {
            _connection.WriterStream.Write(bytes);
            _connection.WriterStream.Flush();
        }
        catch
        {
            // The program closed the terminal first (EIO): not taken, so it is refused like any later key.
            if (bytes.Length > WholeWrite || typist is null) unread.Uncertain(typist, bytes, write);
            else
            {
                unread.NotWritten(write);
                unread.Refused(typist, bytes);
            }
            throw;
        }
        visible = visible && UnreadTerminal.Mode(_connection) == before && !HidesTyping(1);
        unread.Written(typist, bytes, write, before, visible);
    }

    /// <summary>A full-screen program is on the screen, or one of its last rows asks for a secret.</summary>
    private bool HidesTyping(int rows)
    {
        var (tail, cursorLine) = _pump.TryScreenTailAndCursor(rows, 400 * rows);
        return cursorLine is null || ActivityClassifier.IsSecretPrompt(cursorLine)
            || rows > 1 && tail is not null && tail.Split('\n').Any(ActivityClassifier.IsSecretPrompt);
    }

    /// <summary>
    /// The program has ended: takes what its terminal still holds out of it. <paramref name="released"/>: the read ended
    /// because nobody holds the terminal any more; otherwise a program may still read those keys, and none come back.
    /// </summary>
    private void CloseTyping(bool released)
    {
        _typedEcho?.End();
        if (Unread is not { } unread) return;
        // A write to a terminal nobody holds fails at once, so the lock is free; never let the exit wait for it.
        var locked = Monitor.TryEnter(_inputWriteLock, TimeSpan.FromSeconds(1));
        try
        {
            _typingClosed = true;
            // How the program left it. Where that cannot be read (Windows, macOS, a PTY host) nothing comes back: the
            // screen alone cannot tell a password prompt from any other text.
            var mode = UnreadTerminal.Mode(_connection);
            var returnsRefused = mode.Visible && !HidesTyping(3);
            var held = locked && released && Volatile.Read(ref _disposed) == 0 ? UnreadTerminal.Drain(_connection) : null;
            if (held is { } h) unread.Output(h.Output);
            unread.Close(held?.Unread, returnsRefused, !mode.Known || mode.Utf8);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Process {Id}: what was typed ahead could not be read back: {ex.GetType().Name}");
            unread.Close(null, returnsRefused: false);
        }
        finally { if (locked) Monitor.Exit(_inputWriteLock); }
    }
}
