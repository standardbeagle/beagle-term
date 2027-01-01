using System.Text;
using System.Threading.Channels;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.StateSummary;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.StateSummary;

/// <summary>
/// The optional state summarizer (docs/features/state-summarizer.md): what leaves the host (redacted), what comes back
/// (parsed, bounded, marked inferred), when it runs (missing or stale own word, quiet, changed, rate-limited), and that
/// the program's own word always wins over the guess.
/// </summary>
public class StateSummaryTests
{
    // ---- What leaves the host ----

    [Theory]
    [InlineData("export ANTHROPIC_API_KEY=sk-ant-api03-AbCdEf0123456789xyz", "sk-ant-api03")]
    [InlineData("OPENAI_API_KEY: sk-proj-AbCdEfGh0123456789IjKl", "sk-proj-AbCdEfGh")]
    [InlineData("git push https://user:hunter2pass@github.com/x/y", "hunter2pass")]
    [InlineData("curl -H 'Authorization: Bearer abcdef0123456789abcdef' api", "abcdef0123456789abcdef")]
    [InlineData("token ghp_0123456789abcdefghijABCDEFGHIJ012345", "ghp_0123456789")]
    [InlineData("aws AKIAABCDEFGHIJKLMNOP configured", "AKIAABCDEFGHIJKLMNOP")]
    [InlineData("DB_PASSWORD=\"s3cr3t value\" make test", "s3cr3t value")]
    [InlineData("id eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c", "eyJhbGci")]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAA\n-----END OPENSSH PRIVATE KEY-----", "b3BlbnNzaC1rZXktdjEAAAAA")]
    [InlineData("hash 9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08 ok", "9f86d081884c7d659a2feaa0c55ad015")]
    [InlineData("deploy --password hunter2 --now", "hunter2")]
    [InlineData("cli --api-key 'a b c' run", "a b c")]
    [InlineData("sshpass -p letmein ssh host", "letmein")]
    [InlineData("curl -u me:letmein https://example.com", "letmein")]
    public void TheScreen_IsRedactedBeforeItLeaves(string screen, string secret)
    {
        var sent = ScreenRedactor.Redact(screen);
        Assert.DoesNotContain(secret, sent);
        Assert.Contains(ScreenRedactor.Redacted, sent);
    }

    [Fact]
    public void OrdinaryScreenText_IsKept_AndTheBottomIsWhatIsKeptWhenLong()
    {
        const string screen = "Running 412 tests in src/app\n  ✓ login flow (32ms)\nDo you want to proceed? (y/n)";
        Assert.Equal(screen, ScreenRedactor.Redact(screen));
        var longScreen = new string('x', 100) + " " + string.Concat(Enumerable.Repeat("line of output\n", 600)) + "Proceed? (y/n)";
        var sent = ScreenRedactor.Redact(longScreen);
        Assert.Equal(ScreenRedactor.MaxChars, sent.Length);
        Assert.EndsWith("Proceed? (y/n)", sent);
    }

    [Fact]
    public void TheCli_GetsNoPromptAndNoKeyInItsArguments()
    {
        var args = ClaudeCliStateModel.Arguments("claude-haiku-5-5", ScreenStateSummarizer.SystemPrompt, bare: true);
        Assert.Equal("--bare", args[0]);
        Assert.Contains("-p", args);
        Assert.Equal("claude-haiku-5-5", args[args.IndexOf("--model") + 1]);
        Assert.Equal("", args[args.IndexOf("--tools") + 1]);   // no tools: it only reads
        Assert.Contains("--no-session-persistence", args);
        Assert.DoesNotContain(args, a => a.Contains("sk-") || a.Contains("SCREEN"));
        Assert.DoesNotContain("--bare", ClaudeCliStateModel.Arguments("m", "s", bare: false)); // the user's own sign-in needs plugins/keychain
    }

    /// <summary>The CLI makes a folder named after its working directory under CLAUDE_CODE_TMPDIR and never removes it.</summary>
    [SkippableTheory]
    [InlineData("exit 0", false)]
    [InlineData("exit 0", true)]
    [InlineData("exit 3", false)]
    [InlineData("exit 3", true)]
    [InlineData("while :; do : > \"$d/$((n=n+1))\"; done", false)] // writes until it is killed
    [InlineData("while :; do : > \"$d/$((n=n+1))\"; done", true)]
    public async Task NothingTheCliWroteToItsTempFolder_IsLeft(string ending, bool inAFolderOfTheCaller)
    {
        Skip.If(OperatingSystem.IsWindows(), "a shell script stands in for claude");
        using var temp = TestTempDir.Create("summary");
        var cli = Path.Combine(temp.Path, "claude.sh");
        var made = Path.Combine(temp.Path, "made");
        File.WriteAllText(cli, $$"""
            cat >/dev/null
            t="${CLAUDE_CODE_TMPDIR:-{{temp.Path}}/not-given}"
            d="$t/claude-$(id -u)/$(pwd | tr / -)/session"
            mkdir -p "$d" && : > "$d/started" && echo "$t" > "{{made}}.new" && mv "{{made}}.new" "{{made}}"
            echo answer
            {{ending}}
            """);
        var folder = inAFolderOfTheCaller ? Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName : null;
        var model = new ClaudeCliStateModel("/bin/sh", "m", () => null, timeout: TestTimeouts.Hang, leading: [cli]);
        using var stop = new CancellationTokenSource();

        var asked = model.AskInAsync(folder, "", "system", "prompt", stop.Token);
        if (ending.StartsWith("exit", StringComparison.Ordinal))
            Assert.Equal(ending == "exit 0" ? "answer" : null, (await asked)?.Trim());
        else
        {
            await EventWaiters.WaitForConditionAsync(() => File.Exists(made), TestTimeouts.Hang);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
        }

        var given = File.ReadAllText(made).Trim();
        Assert.False(Directory.Exists(given), $"{given} is left");
        if (folder is not null) Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    // ---- What comes back ----

    private static readonly DateTime T0 = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AnAnswer_IsParsedFromItsJsonLine_EvenWithTextAround()
    {
        var g = ScreenStateSummarizer.Parse("Sure.\n{\"state\":\"needs-input\",\"title\":\"Asks to approve the migration\"}\n", T0, "claude-haiku-5-5");
        Assert.Equal(new InferredStatus("needs-input", "Asks to approve the migration", T0, "claude-haiku-5-5"), g);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("I think it is working")]
    [InlineData("{\"state\":\"busy\",\"title\":\"x\"}")]          // not one of the four
    [InlineData("{\"state\":\"working\",\"title\":\"   \"}")]     // no title
    [InlineData("{\"state\":\"working\"")]                       // broken JSON
    public void AnAnswerThatIsNotAGuess_IsNone(string? answer) =>
        Assert.Null(ScreenStateSummarizer.Parse(answer, T0, "m"));

    [Fact]
    public void ATitle_IsMadeSafeAndBounded()
    {
        var g = ScreenStateSummarizer.Parse("{\"state\":\"WORKING\",\"title\":\"Build\\u0007ing\\u202e the app " + new string('a', 200) + "\"}", T0, "m")!;
        Assert.Equal("working", g.State);
        Assert.DoesNotContain('\u0007', g.Title);
        Assert.DoesNotContain('‮', g.Title);
        Assert.True(g.Title.Length <= InferredStatus.MaxTitleChars);
        // Whatever a screen talked the model into repeating, a key is not a title either.
        var leaked = ScreenStateSummarizer.Parse("{\"state\":\"idle\",\"title\":\"key sk-ant-api03-AbCdEf0123456789\"}", T0, "m")!;
        Assert.DoesNotContain("sk-ant", leaked.Title);
    }

    [Fact]
    public void OnTheWire_AGuessSaysItIsOne()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new InferredStatus("idle", "At its prompt", T0, "claude-haiku-5-5").Wire());
        Assert.Contains("\"inferred\":true", json);
        Assert.Contains("\"model\":\"claude-haiku-5-5\"", json);
    }

    // ---- When it runs ----

    [Fact]
    public void AGuess_IsForAMissingOrStaleOwnWord_OnAnAgentOrAnUnreadableProgram()
    {
        var last = T0;
        Assert.True(ScreenStateSummarizer.NeedsGuess(true, "codex", ActivityClassifier.Idle, null, last));
        Assert.True(ScreenStateSummarizer.NeedsGuess(true, null, ActivityClassifier.Unknown, null, last));
        Assert.True(ScreenStateSummarizer.NeedsGuess(true, "claude", ActivityClassifier.Working, last - TimeSpan.FromHours(1), last));
        Assert.False(ScreenStateSummarizer.NeedsGuess(true, "claude", ActivityClassifier.Working, last - TimeSpan.FromMinutes(1), last)); // fresh own word
        Assert.False(ScreenStateSummarizer.NeedsGuess(true, null, ActivityClassifier.Idle, null, last));   // a shell at its prompt
        Assert.False(ScreenStateSummarizer.NeedsGuess(false, "claude", ActivityClassifier.Idle, null, last)); // no screen
        Assert.False(ScreenStateSummarizer.NeedsGuess(true, "claude", ActivityClassifier.Idle, null, null)); // nothing drawn
    }

    [Fact]
    public void Off_WhenTheSettingSaysSo_OrWhenThereIsNoModel()
    {
        var calls = 0;
        (IStateModel?, string) Detect() { calls++; return (new FakeModel(), "fake"); }
        Assert.Null(ScreenStateSummarizer.Create(v => v == ScreenStateSummarizer.EnvVar ? "OFF" : null, Detect));
        Assert.Equal(0, calls); // off means not even looked for
        Assert.Null(ScreenStateSummarizer.Create(_ => null, () => (null, "no claude CLI on this host")));
        Assert.NotNull(ScreenStateSummarizer.Create(_ => null, Detect));
        Assert.Null(ClaudeCliStateModel.Detect(resolve: _ => "claude").Model); // not found: the resolver hands the name back
    }

    // ---- Through a live terminal ----

    private sealed class FakeModel(string answer = "{\"state\":\"needs-input\",\"title\":\"Asks to proceed with the deploy\"}") : IStateModel
    {
        public string Model => "claude-haiku-5-5";
        public List<string> Prompts { get; } = [];
        public Task<string?> AskAsync(string system, string prompt, CancellationToken ct)
        {
            lock (Prompts) Prompts.Add(prompt);
            return Task.FromResult<string?>(answer);
        }
        public int Count { get { lock (Prompts) return Prompts.Count; } }
    }

    private sealed class FeedPty : IPtyConnection
    {
        private readonly Channel<byte[]?> _reads = Channel.CreateUnbounded<byte[]?>();
        private volatile bool _ended;
        public FeedPty() => ReaderStream = new Reader(_reads.Reader);
        public void Feed(string s) => _reads.Writer.TryWrite(Encoding.UTF8.GetBytes(s));
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public void Resize(int cols, int rows) { }
        public void Kill() { _ended = true; _reads.Writer.TryWrite(null); }
        public bool WaitForExit(int milliseconds) => _ended;
        public void Dispose() => Kill();

        private sealed class Reader(ChannelReader<byte[]?> reads) : Stream
        {
            private bool _eof;
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (_eof) return 0;
                var chunk = await reads.ReadAsync(ct);
                if (chunk is null) { _eof = true; return 0; }
                chunk.CopyTo(buffer);
                return chunk.Length;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    private static (ManagedProcess Proc, FeedPty Pty) Terminal(string command)
    {
        var pty = new FeedPty();
        var model = new ProcessModel
        {
            Id = "p-sum-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm", Kind = ProcessKind.Pty,
            Command = command, Name = command, StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        var proc = new ManagedProcess(model, pty, onExited: null) { ProcessTable = () => [] };
        proc.AttachAndStartReading(null);
        return (proc, pty);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && !done(); await Task.Delay(5)) { }
        Assert.True(done());
    }

    [Fact]
    public async Task AQuietAgentThatSaidNothing_GetsAGuess_FromARedactedScreen_AndItsOwnWordWins()
    {
        var (proc, pty) = Terminal("codex");
        pty.Feed("export ANTHROPIC_API_KEY=sk-ant-api03-AbCdEf0123456789xyz\r\nDeploy to production? (y/n) ");
        await Until(() => proc.ScreenTextForSummary(10)?.Contains("Deploy to production") == true);
        var model = new FakeModel();
        var summarizer = new ScreenStateSummarizer(model);
        var later = DateTime.UtcNow + ScreenStateSummarizer.Quiet + TimeSpan.FromSeconds(1);

        var verdict = proc.CurrentActivity(later)!;
        summarizer.Observe(proc, verdict, later);
        await Until(() => proc.CurrentSurface().Inferred is not null);

        var guess = proc.CurrentSurface().Inferred!;
        Assert.Equal(("needs-input", "Asks to proceed with the deploy", "claude-haiku-5-5"), (guess.State, guess.Title, guess.Model));
        Assert.Single(model.Prompts);
        Assert.Contains("Deploy to production", model.Prompts[0]);
        Assert.DoesNotContain("sk-ant", model.Prompts[0]);
        // The guess is never the verdict: the state is what the daemon's own rules say, as before the guess.
        Assert.Equal(verdict.State, proc.CurrentActivity(later)!.State);

        // The same screen is not asked about again.
        summarizer.Observe(proc, proc.CurrentActivity(later + TimeSpan.FromMinutes(5))!, later + TimeSpan.FromMinutes(5));
        Assert.Equal(1, model.Count);

        // The program's own word, newer than the guess, hides it.
        pty.Feed("\u001b]7501;state=working:app=codex\u001b\\");
        await Until(() => proc.ProgramStatus.Count > 0);
        Assert.Null(proc.CurrentSurface().Inferred);
    }

    /// <summary>A terminal whose screen asks something, and the moment it may be read.</summary>
    private static async Task<(ManagedProcess Proc, DateTime Later)> Asking()
    {
        var (proc, pty) = Terminal("codex");
        pty.Feed("Deploy to production? (y/n) ");
        await Until(() => proc.ScreenTextForSummary(10)?.Contains("Deploy to production") == true);
        return (proc, DateTime.UtcNow + ScreenStateSummarizer.Quiet + TimeSpan.FromSeconds(1));
    }

    private static readonly ActivityClassifier.Verdict IdleVerdict = new(ActivityClassifier.Idle);

    [Fact]
    public async Task TheWhyLine_SaysAGuessedQuestion_UnlessTheUserIgnoresTheTerminal_AndNotOnceItIsAnswered()
    {
        var (proc, later) = await Asking();
        var handler = new ProcessRpcHandler(new(), new());
        new ScreenStateSummarizer(new FakeModel()).Observe(proc, IdleVerdict, later);
        await Until(() => proc.CurrentSurface().Inferred is not null);

        const string Asks = "may be waiting on you, by its screen: Asks to proceed with the deploy";
        Assert.Equal(Asks, handler.WhyOf(proc, IdleVerdict, null, later)!.Detail);
        handler.AttentionOf = _ => new WaitAttention.View(null, false, Ignored: true);
        Assert.Null(handler.WhyOf(proc, IdleVerdict, null, later)!.Detail);
        handler.AttentionOf = null;
        Assert.Equal(Asks, handler.WhyOf(proc, IdleVerdict, null, later)!.Detail);

        proc.WriteInput(Convert.ToBase64String("y\r"u8.ToArray()), fromUser: true);
        Assert.Null(handler.WhyOf(proc, IdleVerdict, null, later)!.Detail);
        Assert.Null(proc.CurrentSurface().Inferred);
    }

    [Fact]
    public async Task AQuestionAnsweredWhileTheModelReadsIt_IsNotShown()
    {
        var (proc, later) = await Asking();
        var model = new SlowModel();
        new ScreenStateSummarizer(model).Observe(proc, IdleVerdict, later);
        proc.WriteInput(Convert.ToBase64String("y\r"u8.ToArray()), fromUser: true);
        // On a thread without a synchronization context the guess has landed when SetResult returns.
        await Task.Run(() => model.Answer.SetResult("{\"state\":\"needs-input\",\"title\":\"Asks to proceed with the deploy\"}")).WaitAsync(TestTimeouts.Hang);
        Assert.Null(proc.CurrentSurface().Inferred);
    }

    private sealed class SlowModel : IStateModel
    {
        public string Model => "claude-haiku-5-5";
        public TaskCompletionSource<string?> Answer { get; } = new();
        public Task<string?> AskAsync(string system, string prompt, CancellationToken ct) => Answer.Task;
    }

    [Fact]
    public async Task AnAgentWhoseHooksSpeak_IsNotGuessedAt()
    {
        var (proc, pty) = Terminal("claude");
        pty.Feed("✻ Working… (esc to interrupt)");
        await Until(() => proc.ScreenTextForSummary(10)?.Contains("Working") == true);
        proc.ReportLifecycle(ActivityClassifier.Working, "hook:UserPromptSubmit", null, DateTime.UtcNow);
        var model = new FakeModel();
        var later = DateTime.UtcNow + ScreenStateSummarizer.Quiet + TimeSpan.FromSeconds(1);
        new ScreenStateSummarizer(model).Observe(proc, proc.CurrentActivity(later)!, later);
        await Task.Delay(50);
        Assert.Equal(0, model.Count);
    }

    [Fact]
    public async Task AScreenStillChanging_IsNotRead()
    {
        var (proc, pty) = Terminal("codex");
        pty.Feed("compiling 3/40");
        await Until(() => proc.LastOutputAt is not null);
        var model = new FakeModel();
        new ScreenStateSummarizer(model).Observe(proc, proc.CurrentActivity(DateTime.UtcNow)!, DateTime.UtcNow);
        await Task.Delay(50);
        Assert.Equal(0, model.Count);
    }

    // Every tick (once a second) observes every terminal: a refusal that read the screen first cost the daemon most of its CPU.
    [Fact]
    public async Task ASpentHourlyBudget_ReadsNoScreen_UntilACallIsFreeAgain()
    {
        var model = new FakeModel("{\"state\":\"idle\",\"title\":\"At its prompt\"}");
        var summarizer = new ScreenStateSummarizer(model);
        var spent = DateTime.UtcNow;
        for (var i = 0; i < ScreenStateSummarizer.PerHour; i++)
        {
            var (proc, later) = await Asking();
            summarizer.Observe(proc, IdleVerdict, spent = later);
        }
        Assert.Equal(ScreenStateSummarizer.PerHour, model.Count);

        var (due, at) = await Asking();
        for (var tick = 0; tick < 20; tick++) summarizer.Observe(due, IdleVerdict, at + TimeSpan.FromSeconds(tick));
        Assert.Equal((ScreenStateSummarizer.PerHour, (long)ScreenStateSummarizer.PerHour), (model.Count, summarizer.ScreensRead));

        summarizer.Observe(due, IdleVerdict, spent + TimeSpan.FromMinutes(61));
        Assert.Equal((ScreenStateSummarizer.PerHour + 1, ScreenStateSummarizer.PerHour + 1L), (model.Count, summarizer.ScreensRead));
    }

    [Fact]
    public async Task WhileACallIsRunning_NoOtherScreenIsRead()
    {
        var model = new SlowModel();
        var summarizer = new ScreenStateSummarizer(model);
        var (asked, first) = await Asking();
        summarizer.Observe(asked, IdleVerdict, first);
        var (due, at) = await Asking();
        for (var tick = 0; tick < 20; tick++) summarizer.Observe(due, IdleVerdict, at + TimeSpan.FromSeconds(tick));
        Assert.Equal(1, summarizer.ScreensRead);

        model.Answer.SetResult("{\"state\":\"idle\",\"title\":\"At its prompt\"}");
        await Until(() =>
        {
            summarizer.Observe(due, IdleVerdict, at);
            return summarizer.ScreensRead == 2;
        });
    }

    [Fact]
    public async Task OneTerminal_IsAskedAboutAtMostOncePerInterval()
    {
        var (proc, pty) = Terminal("codex");
        pty.Feed("first screen");
        await Until(() => proc.ScreenTextForSummary(5)?.Contains("first screen") == true);
        var model = new FakeModel("{\"state\":\"idle\",\"title\":\"At its prompt\"}");
        var summarizer = new ScreenStateSummarizer(model);
        var t = DateTime.UtcNow + TimeSpan.FromMinutes(1);
        summarizer.Observe(proc, proc.CurrentActivity(t)!, t);
        await Until(() => model.Count == 1 && proc.CurrentSurface().Inferred is not null);

        pty.Feed("\r\nsecond screen");
        await Until(() => proc.ScreenTextForSummary(5)?.Contains("second screen") == true);
        var soon = t + TimeSpan.FromSeconds(30);
        summarizer.Observe(proc, proc.CurrentActivity(soon)!, soon);
        await Task.Delay(50);
        Assert.Equal(1, model.Count);

        // Past the interval it is asked again (retried until the first call's slot is free: one call at a time).
        var after = t + ScreenStateSummarizer.PerTerminalInterval + TimeSpan.FromSeconds(1);
        await Until(() =>
        {
            summarizer.Observe(proc, proc.CurrentActivity(after)!, after);
            return model.Count == 2;
        });
    }
}
