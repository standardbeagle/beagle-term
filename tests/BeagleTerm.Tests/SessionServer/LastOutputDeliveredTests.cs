using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A program that ends while its window is far behind: the window takes the rest when it can, and only then hears of the
/// end. The reader used to be stopped two seconds after the exit, whatever the window had still to take, so the end of a
/// long listing was missing without a word.
/// </summary>
public class LastOutputDeliveredTests
{
    [Fact]
    public async Task WhatTheWindowIsSlowToTake_IsDeliveredBeforeTheEnd()
    {
        // Two chunks fill the window; the last one waits in the terminal when the program ends.
        var pty = new EndedPty(Chunk('a'), Chunk('b'), Encoding.UTF8.GetBytes("THE LAST LINE"));
        var sink = new MemoryStream();
        await using var client = new ServerClient(
            new StreamReader(Stream.Null), new StreamWriter(sink, leaveOpen: true) { AutoFlush = true });
        var atTheEnd = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var process = new ManagedProcess(Model(), pty, (_, _, _) => atTheEnd.TrySetResult(Sent(sink)), hasScreen: true);
        process.Pump.OutputAckWindow = 1000;
        process.Pump.StallClock = new FakeTimeProvider(); // the window is slow, not gone
        process.AttachAndStartReading(client);
        Assert.True(process.AckOutput(client, 0)); // this window acks what it takes
        pty.Print();
        await UntilAsync(() => process.Pump.ReaderAwaitingAck);

        pty.ExitNow(0);
        // Real time: longer than any fixed limit after the exit this code has had.
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.False(atTheEnd.Task.IsCompleted, "the end was reported with output still to deliver");
        process.AckOutput(client, 1200);

        Assert.EndsWith("THE LAST LINE", await atTheEnd.Task.WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>Whoever presses Ctrl+C wants out of the output; the rest of it need not be shown first.</summary>
    [Theory]
    [InlineData("\u0003", true)]
    [InlineData("\u001b[99;5u", true)]
    [InlineData("\u001b[67;46;3;1;8;1_", true)]
    [InlineData("\u001b[200~a\u0003b\u001b[201~", false)]
    [InlineData("q", false)]
    public async Task CtrlC_EndsTheWaitForAWindowThatIsFarBehind(string input, bool ends)
    {
        foreach (var fromUser in new[] { true, false })
        {
            var pty = new EndedPty(Chunk('a'), Chunk('b'), Encoding.UTF8.GetBytes("THE LAST LINE"));
            await using var client = ClientOn(new MemoryStream());
            using var process = new ManagedProcess(Model(), pty, onExited: null, hasScreen: true);
            process.Pump.OutputAckWindow = 1000;
            process.Pump.StallClock = new FakeTimeProvider(); // the window is slow, not gone
            process.AttachAndStartReading(client);
            Assert.True(process.AckOutput(client, 0));
            pty.Print();
            await UntilAsync(() => process.Pump.ReaderAwaitingAck);

            process.WriteInput(Convert.ToBase64String(Encoding.UTF8.GetBytes(input)), fromUser);

            Assert.Equal(!ends, process.Pump.ReaderAwaitingAck);
            if (ends) await UntilAsync(() => process.Pump.UnackedOutputBytes == 1213);
        }
    }

    [Fact]
    public async Task ATerminalWithOutputStillToDeliver_IsNotReaped_HoweverLongItTakes()
    {
        var pty = new EndedPty(Chunk('a'), Chunk('b'), Encoding.UTF8.GetBytes("THE LAST LINE"));
        await using var client = ClientOn(new MemoryStream());
        using var process = new ManagedProcess(Model(), pty, onExited: null, hasScreen: true);
        process.Pump.OutputAckWindow = 1000;
        process.Pump.StallClock = new FakeTimeProvider(); // the window is slow, not gone
        process.AttachAndStartReading(client);
        Assert.True(process.AckOutput(client, 0));
        pty.Print();
        await UntilAsync(() => process.Pump.ReaderAwaitingAck);
        pty.ExitNow(0);
        await UntilAsync(() => process.Model.State == ProcessModelState.Exited);
        var processes = new ConcurrentDictionary<string, ManagedProcess> { ["p-last"] = process };
        var ages = DateTime.UtcNow + TimeSpan.FromDays(1);

        Assert.Equal(0, SessionManagerInstance.ReapExitedProcesses(processes, cutoff: ages));

        var before = DateTime.UtcNow;
        process.AckOutput(client, 1200);
        await process.ExitSettled.WaitAsync(TestTimeouts.Hang);
        // Kept from the report on, not from the exit: a window that was slow has the whole retention to come back in.
        Assert.Equal(0, SessionManagerInstance.ReapExitedProcesses(processes, cutoff: before));
        Assert.Equal(1, SessionManagerInstance.ReapExitedProcesses(processes, cutoff: ages));
    }

    // ---- a window that was away, or came back in that moment ---------------------------------------------------------

    private static PtyOutputPump SmallPump() => new("p-last", hasScreen: true, 80, 24, ringMaxBytes: 4096, ringMaxChunks: 64,
        new OutputNotificationFrame("process.output", "processId", "p-last"));

    private static ServerClient ClientOn(MemoryStream sink) =>
        new(new StreamReader(Stream.Null), new StreamWriter(sink, leaveOpen: true) { AutoFlush = true });

    private static void Print(PtyOutputPump pump, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        pump.Append(bytes, bytes.Length);
    }

    private static void PrintLines(PtyOutputPump pump, int from, int count)
    {
        for (var i = from; i < from + count; i++) Print(pump, $"line {i}\r\n");
    }

    [Fact]
    public async Task AWindowInTheBackground_GetsWhatIsLeft_BeforeTheEnd()
    {
        var pump = SmallPump();
        var sink = new MemoryStream();
        await using var client = ClientOn(sink);
        pump.BindInitial(client);
        pump.PauseForwarding();
        Print(pump, "the last words");
        pump.ProgramEnded();
        Assert.Equal("", Sent(sink));

        await pump.EndAsync().WaitAsync(TestTimeouts.Hang);

        Assert.Equal("the last words", Sent(sink));
        Assert.True(pump.Ended);
    }

    [Fact]
    public async Task LinesThatWereDropped_AreSaidToBeMissing_UnderTheLastScreen()
    {
        var pump = SmallPump();
        var sink = new MemoryStream();
        await using var client = ClientOn(sink);
        pump.BindInitial(client);
        pump.PauseForwarding();
        PrintLines(pump, 0, PtyScreen.ScrollbackLines + 200);
        pump.ProgramEnded();

        await pump.EndAsync().WaitAsync(TestTimeouts.Hang);

        var sent = Sent(sink);
        Assert.Contains($"line {PtyScreen.ScrollbackLines + 199}", sent);
        Assert.DoesNotContain("line 0\r", sent);
        Assert.EndsWith(Encoding.UTF8.GetString(PtyOutputPump.MissingLine(PtyScreen.ScrollbackLines)), sent);
        Assert.Equal(2, sent.Split("earlier output is missing").Length);
    }

    [Fact]
    public async Task LinesDroppedJustBeforeTheProgramEnded_AreSaidToBeMissing_UnderTheLastOutput()
    {
        var pump = SmallPump();
        var sink = new MemoryStream();
        await using var client = ClientOn(sink);
        pump.BindInitial(client);
        PrintLines(pump, 0, PtyScreen.ScrollbackLines + 200);
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang); // the window reads again while the program runs
        Assert.Contains($"line {PtyScreen.ScrollbackLines + 199}", Sent(sink));
        Assert.DoesNotContain("missing", Sent(sink));

        Print(pump, "the last words");
        pump.ProgramEnded();
        await pump.EndAsync().WaitAsync(TestTimeouts.Hang);

        Assert.EndsWith("the last words" + Encoding.UTF8.GetString(PtyOutputPump.MissingLine(PtyScreen.ScrollbackLines)), Sent(sink));
    }

    [Fact]
    public async Task ARepaintThatHoldsEveryLine_SaysNothingIsMissing()
    {
        var pump = SmallPump();
        var sink = new MemoryStream();
        await using var client = ClientOn(sink);
        pump.BindInitial(client);
        pump.PauseForwarding();
        // More chunks than the ring keeps, fewer lines than the screen does.
        PrintLines(pump, 0, 200);
        pump.ProgramEnded();

        await pump.EndAsync().WaitAsync(TestTimeouts.Hang);

        Assert.Contains("line 0", Sent(sink));
        Assert.Contains("line 199", Sent(sink));
        Assert.DoesNotContain("missing", Sent(sink));
    }

    [Fact]
    public async Task TheEnd_WaitsForAnAttachThatHasClaimedTheTerminal()
    {
        var pump = SmallPump();
        var sink = new MemoryStream();
        await using var client = ClientOn(sink);
        Assert.True(pump.TryClaim(client, null, holdForPaint: true, admit: null, out _));
        Print(pump, "the last words");
        pump.ProgramEnded();

        var end = pump.EndAsync();
        Assert.False(end.IsCompleted);
        Assert.False(pump.Ended);
        await pump.ResumeAsync().WaitAsync(TestTimeouts.Hang);
        await end.WaitAsync(TestTimeouts.Hang);

        Assert.Contains("the last words", Sent(sink));
    }

    [Fact]
    public async Task AnAttachThatIsNeverAnswered_DoesNotHoldTheEndForGood()
    {
        var clock = new FakeTimeProvider();
        var pump = SmallPump();
        pump.StallClock = clock;
        await using var client = ClientOn(new MemoryStream());
        Assert.True(pump.TryClaim(client, null, holdForPaint: true, admit: null, out _));
        pump.ProgramEnded();

        var end = pump.EndAsync();
        Assert.False(end.IsCompleted);
        clock.Advance(pump.EndClaimLimit);
        await end.WaitAsync(TestTimeouts.Hang);

        Assert.True(pump.Ended);
    }

    private sealed class HandlerRig : IAsyncDisposable
    {
        public readonly ConcurrentDictionary<string, ServerClient> Clients = new();
        public readonly ProcessRpcHandler Handler;
        public readonly EndedPty Pty = new(Encoding.UTF8.GetBytes("THE LAST LINE"));
        public readonly ManagedProcess Process;
        public readonly MemoryStream FirstSink = new();
        public readonly ServerClient First;

        public HandlerRig()
        {
            Handler = new ProcessRpcHandler(new(), Clients);
            First = NewClient(FirstSink);
            Process = new ManagedProcess(Model(), Pty, Handler.OnProcessExited, hasScreen: true);
            Handler.SeedProcessForTest(Process);
            Handler.SeedOwnerForTest("p-last", First.Id);
        }

        public ServerClient NewClient(MemoryStream sink)
        {
            var client = ClientOn(sink);
            Clients[client.Id] = client;
            return client;
        }

        public async Task PrintAsync()
        {
            Process.AttachAndStartReading(First);
            Pty.Print();
            await UntilAsync(() => Sent(FirstSink).Contains("THE LAST LINE"));
        }

        public async Task EndAsync(int code)
        {
            await PrintAsync();
            Pty.ExitNow(code);
            await Process.ExitSettled.WaitAsync(TestTimeouts.Hang);
        }

        public async Task<List<JsonElement>> AttachAsync(ServerClient client, MemoryStream sink)
        {
            var request = JsonRpcProtocol.TryParseRequest(
                JsonRpcProtocol.SerializeRequest(7, "process.attach", new { processId = "p-last" }))!;
            await Handler.HandleAsync("process.attach", client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            return Lines(sink);
        }

        public async ValueTask DisposeAsync()
        {
            Process.Dispose();
            foreach (var client in Clients.Values) await client.DisposeAsync();
        }
    }

    private static List<JsonElement> Lines(MemoryStream sink) =>
        Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();

    [Fact]
    public async Task AWindowThatAttachesAfterTheEnd_GetsTheLastScreen_ThenTheExit()
    {
        await using var rig = new HandlerRig();
        await rig.EndAsync(3);
        rig.Clients.TryRemove(rig.First.Id, out _); // the window's connection dropped, and it is back on a new one
        var sink = new MemoryStream();

        var lines = await rig.AttachAsync(rig.NewClient(sink), sink);

        Assert.Equal(3, lines.Count);
        Assert.Equal("Exited", lines[0].GetProperty("result").GetProperty("state").GetString());
        Assert.Equal("process.output", lines[1].GetProperty("method").GetString());
        Assert.Contains("THE LAST LINE", Sent(sink));
        Assert.Equal("process.exited", lines[2].GetProperty("method").GetString());
        Assert.Equal(3, lines[2].GetProperty("params").GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task AWindowThatLosesItsConnectionWhileTheEndIsHandedOver_GetsItOnTheNextOne()
    {
        await using var rig = new HandlerRig();
        await rig.EndAsync(3);
        rig.Clients.TryRemove(rig.First.Id, out _);
        var dropped = rig.NewClient(new MemoryStream());
        await rig.AttachAsync(dropped, new MemoryStream());
        rig.Clients.TryRemove(dropped.Id, out _);
        var sink = new MemoryStream();

        var lines = await rig.AttachAsync(rig.NewClient(sink), sink);

        Assert.Equal("process.exited", lines[^1].GetProperty("method").GetString());
    }

    [Fact]
    public async Task ATerminalThatWasKilled_LeavesNoLastScreen()
    {
        await using var rig = new HandlerRig();
        await rig.PrintAsync();
        rig.Pty.OnKill = () => rig.Pty.ExitNow(137);
        await rig.Process.TerminateAsync().WaitAsync(TestTimeouts.Hang);
        await rig.Process.ExitSettled.WaitAsync(TestTimeouts.Hang);
        rig.Clients.TryRemove(rig.First.Id, out _);
        var sink = new MemoryStream();

        var reply = Assert.Single(await rig.AttachAsync(rig.NewClient(sink), sink));

        Assert.True(reply.TryGetProperty("error", out _));
    }

    /// <summary>Nobody closed this one: its parent ended, and its tile is still there.</summary>
    [Fact]
    public async Task ATerminalEndedWithItsParent_LeavesItsLastScreen()
    {
        await using var rig = new HandlerRig();
        await rig.PrintAsync();
        rig.Pty.OnKill = () => rig.Pty.ExitNow(137);
        rig.Handler.RecordLink("p-last", "ls", new("gone", "gone", Proven: true, EndWithParent: true, "gone"));
        await rig.Process.ExitSettled.WaitAsync(TestTimeouts.Hang);

        await AssertLeavesItsLastScreenAsync(rig);
    }

    [Fact]
    public async Task ATerminalWhoseStopFailed_AndThatEndedByItself_LeavesItsLastScreen()
    {
        await using var rig = new HandlerRig();
        await rig.PrintAsync();
        rig.Pty.OnKill = () => throw new InvalidOperationException("refused");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Process.StopAsync(CancellationToken.None));
        rig.Pty.OnKill = null;
        rig.Pty.ExitNow(0);
        await rig.Process.ExitSettled.WaitAsync(TestTimeouts.Hang);

        await AssertLeavesItsLastScreenAsync(rig);
    }

    /// <summary>Killed, and its parent ends and a second stop fails before it is gone: it was still killed.</summary>
    [Fact]
    public async Task AKilledTerminal_WhoseParentEndsAndWhoseStopFails_LeavesNoLastScreen()
    {
        await using var rig = new HandlerRig();
        await rig.PrintAsync();
        var ignored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Pty.OnKill = () => ignored.TrySetResult();
        var kill = rig.Process.TerminateAsync();
        await ignored.Task.WaitAsync(TestTimeouts.Hang);
        rig.Pty.OnKill = () => throw new InvalidOperationException("refused");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Process.StopAsync(CancellationToken.None));
        rig.Pty.OnKill = () => rig.Pty.ExitNow(137);
        rig.Handler.RecordLink("p-last", "ls", new("gone", "gone", Proven: true, EndWithParent: true, "gone"));
        await kill.WaitAsync(TestTimeouts.Hang);
        await rig.Process.ExitSettled.WaitAsync(TestTimeouts.Hang);
        rig.Clients.TryRemove(rig.First.Id, out _);
        var sink = new MemoryStream();

        var reply = Assert.Single(await rig.AttachAsync(rig.NewClient(sink), sink));

        Assert.True(reply.TryGetProperty("error", out _));
    }

    private static async Task AssertLeavesItsLastScreenAsync(HandlerRig rig)
    {
        rig.Clients.TryRemove(rig.First.Id, out _);
        var sink = new MemoryStream();
        await rig.AttachAsync(rig.NewClient(sink), sink);
        Assert.Contains("THE LAST LINE", Sent(sink));
    }

    [Fact]
    public async Task AnotherClient_IsNotGivenTheEnd_WhileTheOneThatSawItIsThere()
    {
        await using var rig = new HandlerRig();
        await rig.EndAsync(0);
        var sink = new MemoryStream();

        var reply = Assert.Single(await rig.AttachAsync(rig.NewClient(sink), sink));

        Assert.True(reply.TryGetProperty("error", out _));
    }

    // ---- session.*: a terminal on another host, whose window closes it when the reply says it has ended -------------------

    private sealed class SessionRig : IAsyncDisposable
    {
        public readonly ConcurrentDictionary<string, ServerClient> Clients = new();
        public readonly EndedPty Pty = new(Encoding.UTF8.GetBytes("THE LAST LINE"));
        public readonly ManagedSession Session;
        public readonly MemoryStream FirstSink = new();
        public readonly ServerClient First;
        private readonly SessionRpcHandler _handler;

        public SessionRig()
        {
            var managers = new ConcurrentDictionary<string, SessionManagerInstance>();
            _handler = new SessionRpcHandler(new(), Clients, managers, new PsRpcHandler(new SessionManagerRegistry(managers)));
            First = NewClient(FirstSink);
            Session = new ManagedSession("s-last", "ls", "ls", "/", Pty);
            Assert.True(Session.Attach(First, expectPaint: false));
            Assert.True(_handler.AdoptHandedOver(Session));
        }

        public ServerClient NewClient(MemoryStream sink)
        {
            var client = ClientOn(sink);
            Clients[client.Id] = client;
            return client;
        }

        public async Task PrintAsync()
        {
            Pty.Print();
            await UntilAsync(() => SentBySession(FirstSink).Contains("THE LAST LINE"));
        }

        public Task AttachAsync(ServerClient client) => _handler.HandleAsync("session.attach", client,
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, "session.attach",
                new { sessionId = "s-last", takeover = First.Id }))!, CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            Session.Dispose();
            foreach (var client in Clients.Values) await client.DisposeAsync();
        }
    }

    private static string SentBySession(MemoryStream sink) => string.Concat(Lines(sink)
        .Where(l => l.TryGetProperty("method", out var m) && m.GetString() == "output")
        .Select(l => Encoding.UTF8.GetString(l.GetProperty("params").GetProperty("data").GetBytesFromBase64())));

    /// <summary>The window has the last screen in hand when the reply tells it to close the terminal.</summary>
    private static void AssertScreenThenEnded(MemoryStream sink, int exitCode)
    {
        var lines = Lines(sink);
        var reply = lines.FindIndex(l => l.TryGetProperty("result", out _));
        Assert.True(reply > 0, "the reply came before the last screen");
        Assert.All(lines.Take(reply), l => Assert.Equal("output", l.GetProperty("method").GetString()));
        Assert.Contains("THE LAST LINE", SentBySession(sink));
        var result = lines[reply].GetProperty("result");
        Assert.False(result.GetProperty("alive").GetBoolean());
        Assert.Equal(exitCode, result.GetProperty("exitCode").GetInt32());
        Assert.DoesNotContain(lines.Skip(reply + 1), l => l.GetProperty("method").GetString() == "output");
    }

    [Fact]
    public async Task ASessionThatHasEnded_GivesItsLastScreen_BeforeTheReplyThatSaysSo()
    {
        await using var rig = new SessionRig();
        await rig.PrintAsync();
        rig.Pty.ExitNow(3);
        await rig.Session.ExitSettled.WaitAsync(TestTimeouts.Hang);
        var sink = new MemoryStream();

        await rig.AttachAsync(rig.NewClient(sink)).WaitAsync(TestTimeouts.Hang);

        AssertScreenThenEnded(sink, 3);
    }

    [Fact]
    public async Task AnAttachWhileTheExitIsBeingReported_WaitsForTheReport()
    {
        await using var rig = new SessionRig();
        await rig.PrintAsync();
        using var reporting = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        rig.Session.Exited += (_, _) => { reporting.Set(); goOn.Wait(TestTimeouts.Hang); };
        var exit = Task.Run(() => rig.Pty.ExitNow(3));
        Assert.True(await Task.Run(() => reporting.Wait(TestTimeouts.Hang)), "the exit was never reported");
        var sink = new MemoryStream();
        var second = rig.NewClient(sink);

        Assert.True(rig.Session.IsEnding);
        Assert.False(rig.Session.Attach(second, takeover: rig.First.Id));
        var attach = Task.Run(() => rig.AttachAsync(second));
        goOn.Set();
        await attach.WaitAsync(TestTimeouts.Hang);
        await exit.WaitAsync(TestTimeouts.Hang);

        AssertScreenThenEnded(sink, 3);
    }

    [Fact]
    public void EndedScreens_AreBounded_InNumberBytesAndTime()
    {
        var clock = new FakeTimeProvider();
        var ended = new EndedScreens(clock);
        EndedScreen Screen(int bytes) => new(null, new byte[bytes], "{}", 80, 24);

        for (var i = 0; i <= EndedScreens.MaxProcesses; i++)
        {
            ended.Hold($"p{i}", Screen(10));
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }
        Assert.Null(ended.Find("p0"));
        Assert.NotNull(ended.Find("p1"));

        ended.Hold("large", Screen((int)EndedScreens.MaxBytes));
        Assert.NotNull(ended.Find("large"));
        Assert.Null(ended.Find($"p{EndedScreens.MaxProcesses}"));

        clock.Advance(EndedScreens.Lifetime + TimeSpan.FromSeconds(1));
        Assert.Null(ended.Find("large"));
    }

    private static byte[] Chunk(char c) => Enumerable.Repeat((byte)c, 600).ToArray();

    private static ProcessModel Model() => new()
    {
        Id = "p-last", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "ls", Name = "ls", StartedAt = DateTime.UtcNow
    };

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "it never happened");
            await Task.Delay(10);
        }
    }

    /// <summary>All output the window was sent, as text.</summary>
    private static string Sent(MemoryStream sink)
    {
        var text = new StringBuilder();
        foreach (var line in Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("method", out var method) && method.GetString() == "process.output")
                text.Append(Encoding.UTF8.GetString(doc.RootElement.GetProperty("params").GetProperty("data").GetBytesFromBase64()));
        }
        return text.ToString();
    }

    /// <summary>Gives its chunks one read at a time and then stays open, as a Windows pseudoconsole does after its program.</summary>
    private sealed class EndedPty(params byte[][] output) : IPtyConnection
    {
        private volatile bool _exited;

        private readonly TaskCompletionSource _print = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Stream ReaderStream => field ??= new Output(output, _print.Task);
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4246;
        public int ExitCode { get; private set; }
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int milliseconds) => _exited;
        public Action? OnKill { get; set; }
        public void Kill() => OnKill?.Invoke();
        public void Resize(int cols, int rows) { }
        public void Dispose() { }
        public void Print() => _print.TrySetResult();

        public void ExitNow(int code)
        {
            ExitCode = code;
            _exited = true;
            ProcessExited?.Invoke(this, (PtyExitedEventArgs)Activator.CreateInstance(
                typeof(PtyExitedEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: [code], culture: null)!);
        }

        private sealed class Output(byte[][] chunks, Task print) : MemoryStream
        {
            private int _next;

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await print.WaitAsync(cancellationToken);
                if (_next == chunks.Length) await Task.Delay(Timeout.Infinite, cancellationToken);
                var chunk = chunks[_next++];
                chunk.CopyTo(buffer);
                return chunk.Length;
            }
        }
    }
}
