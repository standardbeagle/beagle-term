using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.JobControl;

/// <summary>
/// Ctrl+Z under the daemon's job-control parent: the launch line, the stop detection, and the
/// suspended/resumed notifications a GUI docks on. The wrapper itself runs in the Linux tier
/// (<see cref="JobControlParentLinuxTests"/>); everything here is pure or seam-driven.
/// </summary>
public class JobControlParentTests
{
    [Fact]
    public void Wrap_RunsTheProgramAsAJobOfAMonitorModeBash_WithItsOwnArguments()
    {
        var env = new Dictionary<string, string>();
        var (app, args) = JobControlParent.Wrap("/bin/bash", "claude", ["--resume", "a b"], env);

        Assert.Equal("/bin/bash", app);
        Assert.Equal(["--norc", "--noprofile", "-m", "-c", JobControlParent.Script, JobControlParent.ArgZero,
            "claude", "--resume", "a b"], args);
        Assert.Empty(env);
    }

    [Fact]
    public void Wrap_MovesBashEnvAside_SoTheWrapperSkipsIt_AndTheProgramStillGetsIt()
    {
        var env = new Dictionary<string, string> { ["BASH_ENV"] = "/home/u/.beagle-env", ["X"] = "1" };
        JobControlParent.Wrap("/bin/bash", "vim", null, env);

        Assert.False(env.ContainsKey("BASH_ENV"));
        Assert.Equal("/home/u/.beagle-env", env[JobControlParent.BashEnvHandOff]);
        Assert.Equal("1", env["X"]);
        // The script restores it before the job starts.
        Assert.StartsWith($"if [ -n \"${{{JobControlParent.BashEnvHandOff}+x}}\" ]; then export BASH_ENV=", JobControlParent.Script);
    }

    [Fact]
    public void AParentIsKnownByTheCommandLineWrapMakes_WhateverItsScript()
    {
        var (app, args) = JobControlParent.Wrap("/bin/bash", "pwsh", ["-NoLogo"], new Dictionary<string, string>());
        Assert.True(JobControlParent.IsParentCommandLine([app, .. args]));
        // One an earlier build started, adopted in a live upgrade.
        Assert.True(JobControlParent.IsParentCommandLine(["/bin/bash", "--norc", "--noprofile", "-m", "-c", "older", JobControlParent.ArgZero, "sh"]));
        Assert.False(JobControlParent.IsParentCommandLine(["/bin/bash", "--norc", "--noprofile"]));
        Assert.False(JobControlParent.IsParentCommandLine(["bash", "--norc", "--noprofile", "-m", "-c", "make", "build", "all"]));
        Assert.False(JobControlParent.IsParentCommandLine([""]));
    }

    [Theory]
    [InlineData("4242 (claude) T 100 4242 4242 0", 100, true)]
    [InlineData("4242 (claude) S 100 4242 4242 0", 100, false)]   // running/sleeping: not stopped
    [InlineData("4242 (claude) T 999 4242 4242 0", 100, false)]   // stopped but not OUR child
    [InlineData("4242 (a ) T (b) T 100 1 1 0", 100, true)]         // comm with spaces and parens
    [InlineData("garbage", 100, false)]
    public void IsStopped_ReadsStateAndParent_AfterTheLastParenthesis(string stat, int parent, bool expected)
    {
        // The rest of the line as the kernel writes it: flags … rss (fields 9 to 24).
        var line = ProcStat.Parse(System.Text.Encoding.UTF8.GetBytes(stat + " -1 4194560 1 0 0 0 7 3 0 0 20 0 1 0 500 1000 200 18446744073709551615\n"));
        Assert.Equal(expected, line is { } read && JobControlParent.IsStopped(read, parent));
    }

    [Fact]
    public void FindBash_IsOffOutsideLinux_AndWhenSwitchedOff()
    {
        Assert.Null(JobControlParent.FindBash(_ => true, switchValue: "off"));
        Assert.Null(JobControlParent.FindBash(_ => true, switchValue: "OFF"));
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal("/usr/bin/bash", JobControlParent.FindBash(p => p == "/usr/bin/bash", switchValue: ""));
            Assert.Null(JobControlParent.FindBash(_ => false, switchValue: ""));
        }
        else
        {
            Assert.Null(JobControlParent.FindBash(_ => true, switchValue: ""));
        }
    }

    // --- ManagedProcess + ProcessRpcHandler, driven through the stop/resume seams ---

    private sealed class QuietPty : IPtyConnection
    {
        private readonly System.Threading.Channels.Channel<byte[]> _printed = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        public void Feed(string text) => _printed.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public QuietPty() => ReaderStream = new Reader(this);
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class Reader(QuietPty p) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                var chunk = await p._printed.Reader.ReadAsync(ct);
                chunk.CopyTo(b);
                return chunk.Length;
            }
            public override int Read(byte[] b, int o, int c) => 0;
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    private sealed class Rig
    {
        public readonly ConcurrentDictionary<string, ServerClient> Clients = new();
        public readonly ProcessRpcHandler Handler;
        public readonly ManagedProcess Proc;
        public readonly MemoryStream Sink = new();
        private readonly QuietPty _pty = new();
        public byte[] Written => ((MemoryStream)_pty.WriterStream).ToArray();
        public void Feed(string text) => _pty.Feed(text);
        public readonly ServerClient Owner;
        public volatile bool Stopped;
        public readonly List<int> Continued = [];

        public Rig()
        {
            Handler = new ProcessRpcHandler(new(), Clients);
            Owner = NewClient(Sink);
            var model = new ProcessModel
            {
                Id = "p1", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
                StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
            };
            Proc = new ManagedProcess(model, _pty, onExited: null)
            {
                UnderJobParent = true,
                StoppedProbe = _ => Stopped,
                ResumeSignal = pid => { lock (Continued) Continued.Add(pid); Stopped = false; return true; },
            };
            Proc.SuspensionChanged = (process, suspended) => Handler.PublishSuspension(process, suspended);
            Handler.SeedProcessForTest(Proc);
            Handler.SeedOwnerForTest("p1", Owner.Id);
        }

        public ServerClient NewClient(MemoryStream sink)
        {
            var c = new ServerClient(new StreamReader(Stream.Null),
                new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
            Clients[c.Id] = c;
            return c;
        }
    }

    private static List<string> Told(MemoryStream sink) =>
        Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.TryGetProperty("method", out _))
            .Select(e => e.GetProperty("method").GetString()!)
            .Where(m => m is "process.suspended" or "process.resumed")
            .ToList();

    private static async Task<List<string>> ToldEventually(MemoryStream sink, int count)
    {
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until;)
        {
            var t = Told(sink);
            if (t.Count >= count) return t;
            await Task.Delay(10);
        }
        return Told(sink);
    }

    [Fact]
    public async Task CtrlZ_ThatStopsTheProgram_IsReportedToTheOwner_Once()
    {
        var rig = new Rig();
        rig.Stopped = true; // the parent stops itself as the key lands
        rig.Proc.WriteInput(Convert.ToBase64String([0x1A]));

        Assert.Equal(["process.suspended"], await ToldEventually(rig.Sink, 1));
        Assert.True(rig.Proc.IsSuspended);

        // The publisher's tick finds nothing new: no second notice.
        Assert.False(rig.Proc.RefreshSuspended());
        rig.Handler.PublishSuspension(rig.Proc);
        Assert.Equal(["process.suspended"], Told(rig.Sink));
        // No SIGCONT was sent behind the user's back (ShelllessSuspend would have undone the stop).
        Assert.Empty(rig.Continued);
    }

    [Fact]
    public async Task Resume_ContinuesTheParent_AndReportsResumed()
    {
        var rig = new Rig();
        rig.Stopped = true;
        Assert.True(rig.Proc.RefreshSuspended());

        Assert.True(rig.Proc.Resume());

        Assert.Equal([4242], rig.Continued);
        Assert.False(rig.Proc.IsSuspended);
        Assert.Equal(["process.suspended", "process.resumed"], await ToldEventually(rig.Sink, 2));
    }

    /// <summary>
    /// A program continued with SIGCONT that stops itself again before anybody looks was resumed all the same: the user
    /// is told so, and then that it stopped again.
    /// </summary>
    [Fact]
    public async Task Resume_OfAProgramThatStopsAgainAtOnce_IsStillAResume()
    {
        var rig = new Rig();
        rig.Proc.ResumeSignal = pid => { lock (rig.Continued) rig.Continued.Add(pid); return true; }; // stopped at every look
        rig.Stopped = true;
        Assert.True(rig.Proc.RefreshSuspended());

        Assert.True(rig.Proc.Resume());

        Assert.Equal(["process.suspended", "process.resumed", "process.suspended"], await ToldEventually(rig.Sink, 3));
        Assert.True(rig.Proc.IsSuspended);
        Assert.Equal([4242], rig.Continued);
    }

    /// <summary>
    /// The next stop is seen while the resume is still being told: the window hears of both, in that order. Each notice
    /// read the state again once, so both said "suspended", which it had heard already, and it heard nothing.
    /// </summary>
    [Fact]
    public async Task Resume_StoppedAgainWhileItIsBeingTold_IsToldAsBoth()
    {
        var rig = new Rig { Stopped = true };
        rig.Proc.ResumeSignal = _ => true;
        Assert.True(rig.Proc.RefreshSuspended());
        var tell = rig.Proc.SuspensionChanged!;
        rig.Proc.SuspensionChanged = (process, suspended) =>
        {
            if (!suspended) Assert.True(rig.Proc.IsSuspended || LookFromAnotherThread(rig.Proc));
            tell(process, suspended);
        };

        Assert.True(rig.Proc.Resume());

        Assert.Equal(["process.suspended", "process.resumed", "process.suspended"], await ToldEventually(rig.Sink, 3));
    }

    /// <summary>A look that notes the stop. It waits its turn to tell of it, so only the noting is waited for.</summary>
    private static bool LookFromAnotherThread(ManagedProcess process)
    {
        var look = new Thread(() => process.RefreshSuspended()) { IsBackground = true };
        look.Start();
        return SpinWait.SpinUntil(() => process.IsSuspended, TestTimeouts.Hang);
    }

    /// <summary>A signal that could not be delivered resumed nothing, and nothing is said.</summary>
    [Fact]
    public void Resume_WhoseSignalIsNotDelivered_IsNoResume()
    {
        var rig = new Rig { Stopped = true };
        rig.Proc.ResumeSignal = _ => false;
        Assert.True(rig.Proc.RefreshSuspended());

        Assert.False(rig.Proc.Resume());

        Assert.True(rig.Proc.IsSuspended);
        Assert.Equal(["process.suspended"], Told(rig.Sink));
    }

    [Fact]
    public void SignalKeys_AreNotWrittenToAStoppedProgram_AndAreToARunningOne()
    {
        var rig = new Rig();
        rig.Stopped = true;
        rig.Proc.WriteInput(Convert.ToBase64String([0x03, (byte)'a', 0x1C, 0x1A]));
        rig.Proc.WriteInput(Convert.ToBase64String([0x03]));
        Assert.Equal("a"u8.ToArray(), rig.Written);
        Assert.True(rig.Proc.IsSuspended); // noticed on the way, not a tick later

        rig.Stopped = false;
        rig.Proc.WriteInput(Convert.ToBase64String([0x03]));
        Assert.Equal([(byte)'a', 0x03], rig.Written);
    }

    /// <summary>A key that is thrown away did nothing: what the program asks is still open, and so is what waits in the Inbox.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASignalKey_ThrownAwayAtAStoppedProgram_AnswersNothing(bool fromUser)
    {
        var rig = new Rig();
        var acted = 0;
        rig.Proc.UserTyped = _ => acted++;
        rig.Proc.ReportActivity(ActivityClassifier.NeedsInput, "Delete the branch?", DateTime.UtcNow);
        rig.Stopped = true;

        Type(rig.Proc, [0x03], fromUser);

        Assert.Empty(rig.Written);
        Assert.Equal(ActivityClassifier.NeedsInput, rig.Proc.CurrentActivity(DateTime.UtcNow)?.State);
        Assert.Equal(0, acted);

        // The same key at the running program does answer.
        rig.Stopped = false;
        Type(rig.Proc, [0x03], fromUser);

        Assert.Equal([0x03], rig.Written);
        Assert.NotEqual(ActivityClassifier.NeedsInput, rig.Proc.CurrentActivity(DateTime.UtcNow)?.State);
        Assert.Equal(fromUser ? 1 : 0, acted);
    }

    /// <summary>
    /// What a program does as it is resumed is draw itself again. That is no sign it went on from the question it had
    /// reported (<c>bctl activity report</c>): only what it prints later is.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARedrawOnResume_LeavesTheQuestionAsked(bool onResume)
    {
        var rig = new Rig();
        var clock = Clock(rig);
        rig.Proc.AttachAndStartReading(null);
        await AskAsync(rig, "report");
        clock.Advance(TimeSpan.FromSeconds(10));
        Stop(rig);
        clock.Advance(TimeSpan.FromSeconds(10));

        Resume(rig);
        rig.Proc.Pump.NoteOutputAtForTest(clock.GetUtcNow().UtcDateTime.AddSeconds(onResume ? 0.5 : 5));

        Assert.Equal(onResume, State(rig) == ActivityClassifier.NeedsInput);
    }

    /// <summary>
    /// A key typed at a stopped program waits in its terminal: the question stands until the program runs again and
    /// reads it. Whichever way the program asked, and whether or not the stop had been noticed.
    /// </summary>
    [Theory]
    [InlineData("report", true, true)]
    [InlineData("report", false, false)]
    [InlineData("alias", true, true)]
    [InlineData("alias", false, true)]
    [InlineData("hook", true, true)]
    [InlineData("hook", false, false)]
    public async Task AnAnswerTypedAtAStoppedProgram_CountsWhenItRunsAgain(string how, bool noticed, bool fromUser)
    {
        var rig = new Rig();
        Clock(rig);
        rig.Proc.AttachAndStartReading(null);
        await AskAsync(rig, how);
        if (noticed) Stop(rig); else rig.Stopped = true;

        Type(rig.Proc, "y"u8.ToArray(), fromUser);

        Assert.Equal("y"u8.ToArray(), rig.Written);
        Assert.Equal(ActivityClassifier.NeedsInput, State(rig));

        Resume(rig);
        Assert.NotEqual(ActivityClassifier.NeedsInput, State(rig));
    }

    /// <summary>The program read the held key and asked its next question before anyone had noticed that it runs again.</summary>
    [Theory]
    [InlineData("report")]
    [InlineData("hook")]
    public async Task AQuestionAskedAfterTheHeldAnswer_IsANewOne(string how)
    {
        var rig = new Rig();
        var clock = Clock(rig);
        await AskAsync(rig, how);
        Stop(rig);
        Type(rig.Proc, "y"u8.ToArray(), fromUser: true);
        clock.Advance(TimeSpan.FromSeconds(1));
        await AskAsync(rig, how);

        Resume(rig);

        Assert.Equal(ActivityClassifier.NeedsInput, State(rig));
        Type(rig.Proc, "y"u8.ToArray(), fromUser: true);
        Assert.NotEqual(ActivityClassifier.NeedsInput, State(rig));
    }

    /// <summary>A live upgrade in between: the next daemon knows of the unread answer.</summary>
    [Theory]
    [InlineData("report")]
    [InlineData("hook")]
    public async Task TheHeldAnswer_SurvivesALiveUpgrade(string how)
    {
        var old = new Rig();
        Clock(old);
        await AskAsync(old, how);
        Stop(old);
        Type(old.Proc, "y"u8.ToArray(), fromUser: true);

        var rig = new Rig { Stopped = true };
        Clock(rig);
        rig.Proc.RestoreActivity(JsonSerializer.Deserialize<BeagleTerm.SessionServer.LiveUpgrade.HandedActivity>(
            JsonSerializer.Serialize(old.Proc.DescribeActivity())), DateTime.UtcNow);

        Assert.True(rig.Proc.IsSuspended);
        Assert.Equal(ActivityClassifier.NeedsInput, State(rig));
        Resume(rig);
        Assert.NotEqual(ActivityClassifier.NeedsInput, State(rig));
    }

    /// <summary>A minute ahead, so what the test itself prints is never read as printed long after the question.</summary>
    private static FakeTimeProvider Clock(Rig rig)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(1));
        rig.Proc.StatusClock = clock;
        return clock;
    }

    private static async Task AskAsync(Rig rig, string how)
    {
        var now = rig.Proc.StatusClock.GetUtcNow().UtcDateTime;
        if (how == "report") rig.Proc.ReportActivity(ActivityClassifier.NeedsInput, "Which host?", now);
        else if (how == "hook") rig.Proc.ReportLifecycle(ActivityClassifier.NeedsInput, "hook:Notification", "Which host?", now);
        else await PrintAsync(rig, "\u001b]1337;BeagleState=needs-input\u0007");
        Assert.Equal(ActivityClassifier.NeedsInput, State(rig));
    }

    private static string? State(Rig rig) => rig.Proc.CurrentActivity(rig.Proc.StatusClock.GetUtcNow().UtcDateTime)?.State;

    private static void Stop(Rig rig)
    {
        rig.Stopped = true;
        Assert.True(rig.Proc.RefreshSuspended());
    }

    private static void Resume(Rig rig)
    {
        rig.Stopped = false;
        Assert.True(rig.Proc.RefreshSuspended());
    }

    /// <summary>Output the program prints now, waited for (it is stamped as it is read).</summary>
    private static async Task PrintAsync(Rig rig, string text)
    {
        var before = rig.Proc.LastOutputAt;
        rig.Feed(text);
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; rig.Proc.LastOutputAt == before; await Task.Delay(5))
            Assert.True(DateTime.UtcNow < until, "the output was never read");
    }

    /// <summary>The line the user had begun is still in the program when the Ctrl+C that would have cleared it was thrown away.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASignalKey_ThrownAwayAtAStoppedProgram_LeavesTheUsersLine(bool fromUser)
    {
        var rig = new Rig();
        Type(rig.Proc, "half a li"u8.ToArray(), fromUser: true);
        Assert.True(rig.Proc.Draft.IsOpen(TestTimeouts.Hang));
        rig.Stopped = true;

        Type(rig.Proc, [0x03], fromUser);

        Assert.True(rig.Proc.Draft.IsOpen(TestTimeouts.Hang));
    }

    /// <summary>The other two keys a stopped program does not get settle nothing in the Inbox either.</summary>
    [Theory]
    [InlineData(0x1A)]
    [InlineData(0x1C)]
    public void AnotherSignalKey_ThrownAwayAtAStoppedProgram_SettlesNothingInTheInbox(byte key)
    {
        var rig = new Rig();
        var acted = 0;
        rig.Proc.UserTyped = _ => acted++;
        rig.Stopped = true;

        Type(rig.Proc, [key], fromUser: true);

        Assert.Empty(rig.Written);
        Assert.Equal(0, acted);
    }

    /// <summary>
    /// The automatic "continue" after a restart is called off by what the user does, not by what the program receives: a key
    /// that was thrown away calls it off as well, and so does one another client sent.
    /// </summary>
    [Theory]
    [InlineData(0x03, true)]
    [InlineData(0x1A, true)]
    [InlineData(0x1C, true)]
    [InlineData(0x03, false)]
    public async Task ASignalKey_ThrownAwayAtAStoppedProgram_StillCallsOffTheAutomaticContinue(byte key, bool fromUser)
    {
        var rig = new Rig();
        rig.Proc.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow); // not at its prompt: nothing is typed yet
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var run = new AutoContinue(time) { Enabled = true }.Arm(new ManagedProcessTarget(rig.Handler, rig.Proc),
            new("continue", "cut-1"), new CutEvidence(TurnAtCut.Open, "claude:p1", "test"));
        rig.Stopped = true;

        Type(rig.Proc, [key], fromUser);
        time.Advance(AutoContinue.ArmWait); // a key that was not noticed leaves it armed until its time is up

        Assert.Equal(fromUser ? AutoContinue.Outcome.UserTyped : AutoContinue.Outcome.OtherInput, await run.WaitAsync(TestTimeouts.Hang));
        Assert.Empty(rig.Written);
    }

    /// <summary>Text with a Ctrl+C behind it: the text is written, so it is the user's line; the key that would clear it is not.</summary>
    [Fact]
    public void TextWithASignalKey_AtAStoppedProgram_LeavesTheTextAsTheUsersLine()
    {
        var rig = new Rig { Stopped = true };

        Type(rig.Proc, [.. "abc"u8, 0x03], fromUser: true);

        Assert.Equal("abc"u8.ToArray(), rig.Written);
        Assert.True(rig.Proc.Draft.IsOpen(TestTimeouts.Hang));
    }

    /// <summary>Whoever sends a key that a stopped program does not get is told so, never that it was written.</summary>
    [Theory]
    [InlineData(0x03)]
    [InlineData(0x1A)]
    [InlineData(0x1C)]
    public async Task ASenderWhoseKeyWasThrownAway_IsRefused_WithTheReason(byte key)
    {
        var rig = new Rig { Stopped = true };

        var reply = await Input(rig, [key], new { });

        Assert.Empty(rig.Written);
        var data = reply.GetProperty("error").GetProperty("data");
        Assert.Equal("program-stopped", data.GetProperty("reason").GetString());
        Assert.Equal("program-stopped", data.GetProperty("code").GetString());

        rig.Stopped = false;
        Assert.True((await Input(rig, [key], new { })).GetProperty("result").GetProperty("written").GetBoolean());
        Assert.Equal([key], rig.Written);
    }

    /// <summary>Text with such a key: the text was written, so it is no refusal (the sender would type it twice), but the key is named as missing.</summary>
    [Fact]
    public async Task ASenderWhoseTextWasWrittenWithoutItsKey_IsToldBoth()
    {
        var rig = new Rig { Stopped = true };

        var result = (await Input(rig, [.. "abc"u8, 0x03], new { })).GetProperty("result");

        Assert.Equal("abc"u8.ToArray(), rig.Written);
        Assert.True(result.GetProperty("written").GetBoolean());
        Assert.True(result.GetProperty("signalKeysDropped").GetBoolean());
        Assert.False((await Input(rig, "d"u8.ToArray(), new { })).GetProperty("result").TryGetProperty("signalKeysDropped", out _));
    }

    /// <summary>The user's window shows the stop itself. An error there reads as a lost terminal, so it gets a plain "not written".</summary>
    [Fact]
    public async Task TheUsersWindow_IsToldWithoutAnError()
    {
        var rig = new Rig { Stopped = true };

        var result = (await Input(rig, [0x03], new { window = true })).GetProperty("result");

        Assert.False(result.GetProperty("written").GetBoolean());
        Assert.Equal("program-stopped", result.GetProperty("reason").GetString());
    }

    /// <summary>process.input from the terminal's holder, and its reply.</summary>
    private static async Task<JsonElement> Input(Rig rig, byte[] keys, object client)
    {
        var sink = new MemoryStream();
        var sender = rig.NewClient(sink);
        rig.Handler.SeedOwnerForTest("p1", sender.Id);
        var args = JsonSerializer.SerializeToNode(client)!.AsObject();
        args["processId"] = "p1";
        args["data"] = Convert.ToBase64String(keys);
        var request = BeagleTerm.Terminal.JsonRpcProtocol.TryParseRequest(
            BeagleTerm.Terminal.JsonRpcProtocol.SerializeRequest(7, "process.input", args))!;
        sender.TryDeclareWindow(request); // only when it says window: the GUI does so in an earlier call
        await rig.Handler.HandleAsync("process.input", sender, request, CancellationToken.None);
        return Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement).Single(e => e.TryGetProperty("id", out _));
    }

    private static void Type(ManagedProcess proc, byte[] keys, bool fromUser) =>
        proc.WriteInput(Convert.ToBase64String(keys), fromUser);

    [Theory]
    [InlineData(true)]   // the user's window: a phone resumes what the desktop shows
    [InlineData(false)]  // any other client must still hold the terminal
    public async Task Resume_OfATerminalAnotherClientHolds_IsTheUsersWindowsToAsk(bool window)
    {
        var rig = new Rig();
        rig.Stopped = true;
        rig.Proc.RefreshSuspended();
        rig.Proc.AttachAndStartReading(rig.Owner);
        var sink = new MemoryStream();
        var other = rig.NewClient(sink);
        var request = BeagleTerm.Terminal.JsonRpcProtocol.TryParseRequest(BeagleTerm.Terminal.JsonRpcProtocol.SerializeRequest(
            7, "process.resume", window ? new { processId = "p1", window = true, remote = true } : (object)new { processId = "p1" }))!;

        await rig.Handler.HandleAsync("process.resume", other, request, CancellationToken.None);

        Assert.Equal(window ? 1 : 0, rig.Continued.Count);
        Assert.Equal(!window, rig.Proc.IsSuspended);
    }

    [Fact]
    public void Resume_OfAProgramThatIsNotSuspended_SignalsNothing()
    {
        var rig = new Rig();
        Assert.False(rig.Proc.Resume());
        Assert.Empty(rig.Continued);
        Assert.Empty(Told(rig.Sink));
    }

    [Fact]
    public async Task ANewOwner_IsToldOfAStandingSuspension_ItMissedWhileTheGuiWasAway()
    {
        var rig = new Rig();
        rig.Stopped = true;
        rig.Proc.RefreshSuspended();
        await ToldEventually(rig.Sink, 1);

        var sink2 = new MemoryStream();
        var gui2 = rig.NewClient(sink2);
        rig.Handler.SeedOwnerForTest("p1", gui2.Id);
        rig.Handler.PublishSuspension(rig.Proc); // the activity tick

        Assert.Equal(["process.suspended"], await ToldEventually(sink2, 1));
    }

    [Fact]
    public void AProgramWithoutAJobParent_IsNeverReportedSuspended()
    {
        var rig = new Rig();
        rig.Proc.UnderJobParent = false;
        rig.Stopped = true;
        Assert.False(rig.Proc.RefreshSuspended());
        rig.Handler.PublishSuspension(rig.Proc);
        Assert.False(rig.Proc.IsSuspended);
        Assert.Empty(Told(rig.Sink));
    }
}
