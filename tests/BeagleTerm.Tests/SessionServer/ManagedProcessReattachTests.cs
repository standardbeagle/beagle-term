using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Rebinding a surviving PTY to a NEW connection — the half of the tmux contract that decides
/// whether a restored terminal is alive or just drawn.
///
/// <para>
/// The GUI restored an inline PTY (a <c>/claude</c> chat, an <c>htop</c>) by calling
/// <c>process.foreground</c>. That was the bug: <c>ForegroundAsync</c> flips state and drains the
/// output ring, but never touches <c>_attachedClient</c>. After an app restart that field has
/// been nulled (the old client faulted), so the drain returns immediately and every subsequent
/// byte goes nowhere. The panel came back with the right label and stayed permanently empty.
/// </para>
/// <para>
/// Two further defects sat behind it, both of which would have turned the fix into a visible
/// error instead of a working terminal:
/// </para>
/// <list type="number">
/// <item>disconnect cleanup dropped ownership but left the state <c>Running</c>, and
/// <c>Running -&gt; Running</c> is not a legal transition, so attach was refused;</item>
/// <item>a hard kill leaves no cleanup at all, so attach must be able to take over a process
/// whose attached client is merely dead.</item>
/// </list>
///
/// Deterministic and cross-platform (scripted fake PTY, no shell), so it runs in the fast gate —
/// unlike the ProcessSpawn tests, which skip on Windows and cannot cover this.
/// </summary>
public class ManagedProcessReattachTests
{
    [Fact]
    public async Task Foreground_CannotReattachAfterARestart_AndDeliversNothingToTheNewClient()
    {
        using var h = Harness.Create();

        // The GUI dies. The client faults, and the delivery path releases it — but nothing
        // changes the STATE, so the process is still nominally Running.
        h.FaultClient();
        h.Pty.Reader.Emit(Bytes("while-away"));
        await h.Pty.Reader.WaitDrainedAsync();

        // A new connection arrives and does what the restore path used to do.
        var (newClient, newSink) = Harness.NewClient();

        // Refused outright: ForegroundAsync transitions INTO Running, and Running -> Running is
        // not a legal transition. So the old restore path did not merely fail to rebind — the
        // server answered "Cannot foreground process in state 'Running'" and the GUI was left
        // with a rendered panel and an error it did nothing with.
        Assert.False(await h.Process.ForegroundAsync());

        h.Pty.Reader.Emit(Bytes("after-foreground"));
        await h.Pty.Reader.WaitDrainedAsync();
        await Task.Delay(100);

        // And either way no byte reaches the new client: foreground never binds it.
        Assert.Empty(Harness.Decode(newSink));
    }

    [Fact]
    public async Task Attach_RebindsTheClient_AndReplaysWhatArrivedWhileNobodyWasListening()
    {
        using var h = Harness.Create();

        h.FaultClient();
        h.Pty.Reader.Emit(Bytes("while-away"));
        await h.Pty.Reader.WaitDrainedAsync();

        var (newClient, newSink) = Harness.NewClient();
        Assert.True(await h.Process.AttachAsync(newClient, cols: null, rows: null));

        var replayed = Harness.Decode(newSink);
        Assert.Contains(replayed, s => s.Contains("while-away", StringComparison.Ordinal));

        // And live output flows from here on — restored, not just repainted once.
        h.Pty.Reader.Emit(Bytes("after-attach"));
        await h.Pty.Reader.WaitDrainedAsync();
        await WaitUntilAsync(() => Harness.Decode(newSink)
            .Any(s => s.Contains("after-attach", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Attach_TakesOverAProcessLeftRunningByAHardKill()
    {
        using var h = Harness.Create();

        // A hard kill: the client is gone but nothing detached the process, so it is still
        // Running with a stale client. Running -> Running is not a legal transition, so an
        // attach that relied on the state machine alone was refused outright.
        h.FaultClient();
        Assert.Equal(ProcessModelState.Running, h.Process.Model.State);

        var (newClient, _) = Harness.NewClient();
        Assert.True(await h.Process.AttachAsync(newClient, cols: null, rows: null),
            "attach must take over a process whose attached client is dead");
    }

    [Fact]
    public async Task Attach_DoesNotStealAProcessFromAHealthyClient()
    {
        using var h = Harness.Create();

        // The original client is alive and attached. A second connection must not be able to
        // silently take its terminal away.
        var (intruder, _) = Harness.NewClient();
        Assert.False(await h.Process.AttachAsync(intruder, cols: null, rows: null));

        h.Pty.Reader.Emit(Bytes("still-mine"));
        await h.Pty.Reader.WaitDrainedAsync();
        await WaitUntilAsync(() => h.Delivered.Any(s => s.Contains("still-mine", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DetachIf_ReleasesOnlyTheClientThatStillHoldsIt()
    {
        using var h = Harness.Create();

        // A stale cleanup arriving after someone else attached must not tear down the new
        // attachment — the disconnect path runs asynchronously and can lose that race.
        h.FaultClient();
        var (newClient, newSink) = Harness.NewClient();
        Assert.True(await h.Process.AttachAsync(newClient, cols: null, rows: null));

        Assert.False(h.Process.DetachIf(h.Client), "the old client no longer holds this process");

        h.Pty.Reader.Emit(Bytes("survives-stale-cleanup"));
        await h.Pty.Reader.WaitDrainedAsync();
        await WaitUntilAsync(() => Harness.Decode(newSink)
            .Any(s => s.Contains("survives-stale-cleanup", StringComparison.Ordinal)));
    }

    [Fact]
    public void DetachIf_MovesTheProcessOutOfRunning_SoAttachCanComeBack()
    {
        using var h = Harness.Create();

        Assert.True(h.Process.DetachIf(h.Client));
        Assert.Equal(ProcessModelState.Detached, h.Process.Model.State);
    }

    // --- Pipes (no screen): the ring is the transcript, not a fallback ---------------------

    [Fact]
    public async Task PipesAttach_ReplaysTheWholeTranscript_NotJustWhatArrivedWhileDetached()
    {
        using var h = Harness.Create(hasScreen: false);

        // Delivered live to the first client. In screen mode this chunk would be consumed on
        // delivery; for a pipes process it must stay in the ring, because it IS the transcript
        // the next client rebuilds the conversation from.
        h.Pty.Reader.Emit(Bytes("{\"line\":1}\n"));
        await h.Pty.Reader.WaitDrainedAsync();
        await WaitUntilAsync(() => h.Delivered.Any(s => s.Contains("\"line\":1", StringComparison.Ordinal)));

        h.FaultClient();
        h.Pty.Reader.Emit(Bytes("{\"line\":2}\n"));
        await h.Pty.Reader.WaitDrainedAsync();

        var (newClient, newSink) = Harness.NewClient();
        Assert.True(await h.Process.AttachAsync(newClient, cols: null, rows: null));

        await WaitUntilAsync(() =>
        {
            var replayed = Harness.Decode(newSink);
            return replayed.Any(s => s.Contains("\"line\":1", StringComparison.Ordinal))
                && replayed.Any(s => s.Contains("\"line\":2", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task PipesAttach_ReplaysFromTheTop_EvenForTheClientAlreadyAttached()
    {
        using var h = Harness.Create(hasScreen: false);

        h.Pty.Reader.Emit(Bytes("replay-me\n"));
        await h.Pty.Reader.WaitDrainedAsync();
        await WaitUntilAsync(() => h.Delivered.Any(s => s.Contains("replay-me", StringComparison.Ordinal)));

        // The ServerClient is the GUI backend's bridge connection — a MULTIPLEXER whose identity
        // survives a page reload while the frontend behind it restarts empty. So attach must
        // replay for the "same" client too: keying on identity is what made a reload reattach
        // to a silent chat. Only a fresh, empty panel sends process.attach for a pipes process,
        // so the replay cannot double-render a live one.
        Assert.True(await h.Process.AttachAsync(h.Client, cols: null, rows: null));
        await WaitUntilAsync(() =>
            h.Delivered.Count(s => s.Contains("replay-me", StringComparison.Ordinal)) == 2);
    }

    /// <summary>
    /// A claim's replay-from-the-top must survive a delivery that was already in flight.
    ///
    /// <para>
    /// <c>TryClaim</c> reset the watermark to -1 under the buffer lock, but a drain that had
    /// peeked a chunk BEFORE the claim was still awaiting its send; when that send returned it
    /// ran <c>if (seq &gt; _deliveredThroughSeq) _deliveredThroughSeq = seq</c> and moved the
    /// watermark forward again. The new reader's replay then began after that chunk — a restored
    /// <c>/claude</c> panel missing the head of its conversation. The drain now captures the claim
    /// epoch with the chunk and only advances the watermark if no claim happened meanwhile.
    /// </para>
    /// </summary>
    [Fact]
    public async Task PipesClaim_DuringAnInFlightDelivery_StillReplaysFromTheTop()
    {
        var pty = new ScriptedPty();
        var model = new ProcessModel
        {
            Id = "proc-claim-epoch",
            SessionManagerId = "sm",
            Kind = ProcessKind.Pty,
            Command = "x",
            Name = "x",
            StartedAt = DateTime.UtcNow
        };

        // The first holder's first write blocks: the window in which a delivery is in flight.
        var gate = new GatedSink();
        var holder = new ServerClient(
            new StreamReader(Stream.Null),
            new StreamWriter(gate, leaveOpen: true) { AutoFlush = true });
        using var process = new ManagedProcess(model, pty, onExited: null, hasScreen: false);
        process.AttachAndStartReading(holder);

        pty.Reader.Emit(Bytes("{\"line\":1}\n"));
        await gate.Started.WaitAsync(TestTimeouts.Hang);

        // A new reader claims while that send is still awaiting the old holder's socket.
        var (newClient, newSink) = Harness.NewClient();
        Assert.True(process.TryClaim(newClient, cols: null, rows: null, takeover: holder.Id));

        gate.Release();
        await process.ResumeAfterAttachAsync();

        await WaitUntilAsync(() => Harness.Decode(newSink)
            .Any(s => s.Contains("\"line\":1", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A pipes ring that overflows must not have the truncation marker written into its stream.
    ///
    /// <para>
    /// The marker is text for a human reading a terminal. A pipe's bytes are a line protocol
    /// (<c>/claude</c>'s JSONL), so <c>[beagleterm: N bytes of detached output dropped]</c> landed
    /// in the middle of it as a line no parser could read.
    /// </para>
    /// </summary>
    [Fact]
    public async Task PipesOverflow_NeverInjectsTheDropMarkerIntoTheProtocolStream()
    {
        // Room for two 9-byte lines; the third evicts the first.
        using var h = Harness.Create(hasScreen: false, ringBytes: 18);
        Assert.True(h.Process.DetachIf(h.Client));

        foreach (var n in new[] { 1, 2, 3 })
        {
            h.Pty.Reader.Emit(Bytes($"{{\"n\":{n}}}\r\n"));
            await h.Pty.Reader.WaitDrainedAsync();
        }

        var (newClient, newSink) = Harness.NewClient();
        Assert.True(await h.Process.AttachAsync(newClient, cols: null, rows: null));
        await WaitUntilAsync(() => Harness.Decode(newSink)
            .Any(s => s.Contains("\"n\":3", StringComparison.Ordinal)));

        // Later output is still delivered, and the settled counter does not resurface as a marker.
        h.Pty.Reader.Emit(Bytes("{\"n\":4}\r\n"));
        await WaitUntilAsync(() => Harness.Decode(newSink)
            .Any(s => s.Contains("\"n\":4", StringComparison.Ordinal)));

        var delivered = Harness.Decode(newSink);
        Assert.DoesNotContain(delivered, s => s.Contains("beagleterm", StringComparison.Ordinal));
        Assert.DoesNotContain(delivered, s => s.Contains("\"n\":1", StringComparison.Ordinal));
    }

    /// <summary>
    /// After the ring overflows, a pipes replay must still begin on a line boundary.
    ///
    /// <para>
    /// Eviction is per chunk, and a chunk is whatever one read returned — so the oldest retained
    /// chunk could begin in the middle of a JSON line, and a restored <c>/claude</c> panel's
    /// parser was handed a broken first line. The remainder of the cut line now goes with the
    /// chunk that held its start.
    /// </para>
    /// </summary>
    [Fact]
    public async Task PipesOverflow_ReplayBeginsOnALineBoundary()
    {
        // 12 + 12 bytes fit; the third chunk evicts the first, which ends inside line 2.
        using var h = Harness.Create(hasScreen: false, ringBytes: 30);
        Assert.True(h.Process.DetachIf(h.Client));

        foreach (var chunk in new[] { "{\"n\":1}\n{\"n\"", ":2}\n{\"n\":3}\n", "{\"n\":4}\n" })
        {
            h.Pty.Reader.Emit(Bytes(chunk));
            await h.Pty.Reader.WaitDrainedAsync();
        }

        var (newClient, newSink) = Harness.NewClient();
        Assert.True(await h.Process.AttachAsync(newClient, cols: null, rows: null));
        await WaitUntilAsync(() => Harness.Decode(newSink)
            .Any(s => s.Contains("\"n\":4", StringComparison.Ordinal)));

        var replay = string.Concat(Harness.Decode(newSink));
        Assert.Equal("{\"n\":3}\n{\"n\":4}\n", replay);
        foreach (var line in replay.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var _ = JsonDocument.Parse(line); // every replayed line is a whole JSON line
        }
    }

    /// <summary>The same overflow on a terminal's ring is untouched: its bytes have no lines.</summary>
    [Fact]
    public async Task ScreenOverflow_RingIsNotLineTrimmed()
    {
        using var h = Harness.Create(hasScreen: true, ringBytes: 30);
        Assert.True(h.Process.DetachIf(h.Client));

        foreach (var chunk in new[] { "{\"n\":1}\n{\"n\"", ":2}\n{\"n\":3}\n", "{\"n\":4}\n" })
        {
            h.Pty.Reader.Emit(Bytes(chunk));
            await h.Pty.Reader.WaitDrainedAsync();
        }

        await WaitUntilAsync(() => h.Process.BufferedChunkCount == 2);
        Assert.Equal(20, h.Process.BufferedBytes);
    }

    /// <summary>
    /// A chunk that arrives WHILE the attach paint is being sent must survive it and follow it.
    ///
    /// <para>
    /// The paint used to be sent outside the delivery gate and then <c>Clear()</c> the ring: a
    /// chunk appended during the send was not on the painted screen and no longer in the ring,
    /// so it was simply lost — and, sent outside the gate, the paint could also land BEHIND live
    /// output it was meant to precede. The paint now runs under the gate, drops only through the
    /// ring watermark captured with the snapshot, and the live drain holds until it has landed
    /// (<c>_paintPending</c>), exactly as <c>ManagedSession</c> already did.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Attach_KeepsOutputThatArrivesDuringThePaint_AndDeliversItAfterwards()
    {
        using var h = Harness.Create();

        h.FaultClient();
        h.Pty.Reader.Emit(Bytes("before-paint"));
        await h.Pty.Reader.WaitDrainedAsync();

        // A client whose FIRST write (the screen paint) blocks until released: the window in
        // which a live chunk can arrive mid-paint, held open deterministically.
        var sink = new GatedSink();
        var client = new ServerClient(
            new StreamReader(Stream.Null),
            new StreamWriter(sink, leaveOpen: true) { AutoFlush = true });

        var attach = h.Process.AttachAsync(client, cols: null, rows: null);
        await sink.Started.WaitAsync(TestTimeouts.Hang);

        h.Pty.Reader.Emit(Bytes("during-paint"));
        await h.Pty.Reader.WaitDrainedAsync();
        await Task.Delay(100); // let the read loop append it and park on the delivery gate

        sink.Release();
        Assert.True(await attach);

        await WaitUntilAsync(() => Harness.Decode(sink.Snapshot())
            .Any(s => s.Contains("during-paint", StringComparison.Ordinal)));

        var delivered = Harness.Decode(sink.Snapshot());
        var paintIndex = delivered.FindIndex(s => s.Contains("before-paint", StringComparison.Ordinal));
        var liveIndex = delivered.FindIndex(s => s.Contains("during-paint", StringComparison.Ordinal));
        Assert.True(paintIndex >= 0, "the paint must show what arrived before the attach");
        Assert.True(liveIndex > paintIndex, "the mid-paint chunk must follow the paint, not precede it");
        Assert.Equal(1, delivered.Count(s => s.Contains("during-paint", StringComparison.Ordinal)));
    }

    /// <summary>
    /// The claim and the catch-up are separable, so <c>process.attach</c> can write its RESPONSE
    /// between them.
    ///
    /// <para>
    /// <c>ManagedProcess.AttachAsync</c> replayed before returning, and the handler replied after
    /// it — so for a PIPES process (a <c>/claude</c> chat, whose replay is the entire retained
    /// transcript from <c>_deliveredThroughSeq = -1</c>) the whole conversation went out ahead of
    /// the reply that names the process. The GUI binds its processId on that reply and drops
    /// notifications for processes it has not heard of, so a restored panel came back empty.
    /// Both siblings already order it the other way and say why: <c>session.attach</c> writes the
    /// response then calls <c>ReplayBufferedOutputAsync</c>, and <c>acp.attach</c> documents it
    /// outright.
    /// </para>
    /// <para>
    /// Fails before the fix: <c>TryClaim</c> / <c>ResumeAfterAttachAsync</c> did not exist —
    /// there was no point at which the handler could interleave its reply, because the single
    /// <c>AttachAsync</c> had already replayed by the time it returned.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Claim_DeliversNothingUntilResume_SoTheAttachReplyCanGoFirst()
    {
        // hasScreen: false — a pipes process, whose ring IS the transcript and is replayed whole.
        using var h = Harness.Create(hasScreen: false);

        h.Pty.Reader.Emit(Bytes("earlier-transcript"));
        await h.Pty.Reader.WaitDrainedAsync();
        h.FaultClient();

        var (newClient, newSink) = Harness.NewClient();

        Assert.True(h.Process.TryClaim(newClient, cols: null, rows: null));

        // The window the handler writes its reply in. Nothing may have been pushed yet.
        await Task.Delay(100);
        Assert.Empty(Harness.Decode(newSink));

        await h.Process.ResumeAfterAttachAsync();

        Assert.Contains(Harness.Decode(newSink),
            s => s.Contains("earlier-transcript", StringComparison.Ordinal));
    }

    /// <summary>
    /// Live output that arrives between a pipes claim and its resume must wait for the resume.
    ///
    /// <para>
    /// <c>TryClaim</c> held live delivery only in screen mode (<c>_paintPending = _hasScreen</c>),
    /// so for a pipes process a chunk arriving while <c>process.attach</c> was still writing its
    /// reply woke the read loop's drain, which replayed the transcript from the top (the claim had
    /// reset the watermark) BEFORE the reply. The GUI drops <c>process.output</c> for a processId it
    /// has not bound yet, the watermark advanced anyway, and the head of a restored <c>/claude</c>
    /// conversation — including the init line carrying the <c>session_id</c> Resume needs — was
    /// gone for good.
    /// </para>
    /// </summary>
    [Fact]
    public async Task PipesClaim_HoldsLiveOutputUntilResume_ThenReplaysContiguouslyFromTheTop()
    {
        using var h = Harness.Create(hasScreen: false);
        Assert.True(h.Process.DetachIf(h.Client));

        foreach (var n in new[] { 0, 1, 2 })
        {
            h.Pty.Reader.Emit(Bytes($"{{\"n\":{n}}}\n"));
            await h.Pty.Reader.WaitDrainedAsync();
        }

        var (newClient, newSink) = Harness.NewClient();
        Assert.True(h.Process.TryClaim(newClient, cols: null, rows: null));

        // The process keeps talking while the handler writes its attach reply.
        h.Pty.Reader.Emit(Bytes("{\"n\":3}\n"));
        await h.Pty.Reader.WaitDrainedAsync();
        await Task.Delay(150); // let the read loop append it and run its drain

        Assert.Empty(Harness.Decode(newSink)); // nothing may precede the reply

        await h.Process.ResumeAfterAttachAsync();
        await WaitUntilAsync(() => Harness.Decode(newSink)
            .Any(s => s.Contains("\"n\":3", StringComparison.Ordinal)));

        Assert.Equal("{\"n\":0}\n{\"n\":1}\n{\"n\":2}\n{\"n\":3}\n", string.Concat(Harness.Decode(newSink)));
    }

    /// <summary>
    /// A disposal must not strand a delivery parked on the deliver gate. Dispose used to dispose
    /// the gate: the holder's Release then threw on it and the waiter was abandoned, so a
    /// <c>process.attach</c> waiting behind a drain never answered and heartbeated forever.
    /// </summary>
    [Fact]
    public async Task Dispose_DoesNotStrandADeliveryWaitingOnTheGate()
    {
        using var h = Harness.Create(hasScreen: false);
        var gate = h.Process.Pump.DeliverGateForTest;

        // Stand in for a drain that is mid-send when the process is torn down.
        Assert.True(await gate.WaitAsync(TestTimeouts.Hang));
        var (client, _) = Harness.NewClient();
        var parked = h.Process.ResumeAfterAttachAsync();
        Assert.False(parked.IsCompleted);

        h.Process.Dispose();
        gate.Release(); // the drain's finally

        await parked.WaitAsync(TestTimeouts.Hang);
    }

    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail("condition not met within the timeout");
    }

    /// <summary>
    /// The holder the ownership rules read is a LIVE one. A holder whose connection ended — here
    /// superseded by its own window's new connection, before any output had a chance to fault it —
    /// still names the process in <see cref="ManagedProcess.AttachedClientId"/>, but input must not be
    /// refused for it: attach already claims from it without naming it, and the user's window was
    /// refused keys as "held by another window" by a connection that no longer existed.
    /// </summary>
    [Fact]
    public void LiveHolderId_IsNullOnceTheHoldersConnectionHasEnded_WhileAttachedClientIdStillNamesIt()
    {
        using var h = Harness.Create();
        Assert.Equal(h.Client.Id, h.Process.LiveHolderId);

        h.Client.Supersede();

        Assert.Equal(h.Client.Id, h.Process.AttachedClientId);
        Assert.Null(h.Process.LiveHolderId);
        // And the claim rule agrees: a new client attaches without naming the dead holder.
        var (newClient, _) = Harness.NewClient();
        Assert.True(h.Process.TryClaim(newClient, cols: null, rows: null));
        Assert.Equal(newClient.Id, h.Process.LiveHolderId);
    }

    private sealed class Harness : IDisposable
    {
        public required ScriptedPty Pty { get; init; }
        public required ManagedProcess Process { get; init; }
        public required ServerClient Client { get; init; }
        public required MemoryStream Sink { get; init; }

        public List<string> Delivered => Decode(Sink);

        /// <summary>Decoded payloads of the <c>process.output</c> notifications written so far.</summary>
        public static List<string> Decode(MemoryStream sink) => Decode(sink.ToArray());

        public static List<string> Decode(byte[] bytes)
        {
            var raw = Encoding.UTF8.GetString(bytes);
            var result = new List<string>();
            foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("method", out var m) ||
                    m.GetString() != "process.output")
                    continue;
                var data = doc.RootElement.GetProperty("params").GetProperty("data").GetString()!;
                result.Add(Encoding.UTF8.GetString(Convert.FromBase64String(data)));
            }
            return result;
        }

        public static (ServerClient Client, MemoryStream Sink) NewClient()
        {
            var sink = new MemoryStream();
            var client = new ServerClient(
                new StreamReader(Stream.Null),
                new StreamWriter(sink, leaveOpen: true) { AutoFlush = true });
            return (client, sink);
        }

        /// <summary>
        /// Kills the attached client's transport the way a closed GUI does, and pushes one chunk
        /// so the delivery path observes the fault and releases it — which is the state a
        /// restarted app actually finds.
        /// </summary>
        public void FaultClient()
        {
            Client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Pty.Reader.Emit(Bytes("into-the-void"));
            Pty.Reader.WaitDrainedAsync().GetAwaiter().GetResult();
            Task.Delay(100).GetAwaiter().GetResult();
        }

        public static Harness Create(bool hasScreen = true, long? ringBytes = null)
        {
            var pty = new ScriptedPty();
            var model = new ProcessModel
            {
                Id = "proc-reattach",
                SessionManagerId = "sm",
                Kind = ProcessKind.Pty,
                Command = "x",
                Name = "x",
                StartedAt = DateTime.UtcNow
            };
            var (client, sink) = NewClient();

            var process = ringBytes is { } bytes
                ? new ManagedProcess(model, pty, onExited: null, bytes, detachBufferMaxChunks: 64, hasScreen)
                : new ManagedProcess(model, pty, onExited: null, hasScreen);
            process.AttachAndStartReading(client);

            return new Harness { Pty = pty, Process = process, Client = client, Sink = sink };
        }

        public void Dispose()
        {
            Process.Dispose();
            Sink.Dispose();
        }
    }

    /// <summary>
    /// A write sink whose FIRST write blocks until <see cref="Release"/> is called; everything
    /// after that passes straight through. Holds the paint of an attach open so a test can
    /// deliver output into the middle of it.
    /// </summary>
    private sealed class GatedSink : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the first write has begun (and is now blocked).</summary>
        public Task Started => _started.Task;

        public void Release() => _release.TrySetResult();

        public byte[] Snapshot() { lock (_inner) return _inner.ToArray(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            _started.TrySetResult();
            await _release.Task.WaitAsync(ct);
            lock (_inner) _inner.Write(buffer.Span);
        }

        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) =>
            WriteAsync(b.AsMemory(o, c), ct).AsTask();

        public override void Write(byte[] b, int o, int c)
        {
            _started.TrySetResult();
            _release.Task.GetAwaiter().GetResult();
            lock (_inner) _inner.Write(b, o, c);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
    }

    /// <summary>Emits queued chunks from ReadAsync, then blocks until EOF is signaled.</summary>
    private sealed class ScriptedReader : Stream
    {
        private readonly ConcurrentQueue<byte[]> _pending = new();
        private readonly SemaphoreSlim _available = new(0);
        private volatile bool _eof;
        public bool Ended => _eof;

        public void Emit(byte[] data)
        {
            _pending.Enqueue(data);
            _available.Release();
        }

        public void SignalEof()
        {
            _eof = true;
            _available.Release();
        }

        public async Task WaitDrainedAsync()
        {
            var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
            while (!_pending.IsEmpty && Environment.TickCount64 < deadline)
                await Task.Delay(10);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (true)
            {
                await _available.WaitAsync(ct);
                if (_pending.TryDequeue(out var chunk))
                {
                    var n = Math.Min(chunk.Length, buffer.Length);
                    chunk.AsMemory(0, n).CopyTo(buffer);
                    return n;
                }
                if (_eof) return 0;
            }
        }

        public override int Read(byte[] b, int o, int c) =>
            ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    private sealed class ScriptedPty : IPtyConnection
    {
        public ScriptedReader Reader { get; } = new();

        public int Pid => 1234;
        public int ExitCode => 0;
        public Stream ReaderStream => Reader;
        public Stream WriterStream { get; } = new MemoryStream();

#pragma warning disable CS0067 // Raised only by tests that need it; this one does not.
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067

        public void Resize(int cols, int rows) { }
        public void Kill() { }
        public bool WaitForExit(int milliseconds) => Reader.Ended;
        public void Dispose() { Reader.SignalEof(); Reader.Dispose(); WriterStream.Dispose(); }
    }
}
