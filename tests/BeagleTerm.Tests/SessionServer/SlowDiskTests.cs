using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Sessions;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SlowDiskCollection
{
    // Serial: the tests swap the process-wide daemon log onto a stream that stops answering, and
    // any other test logging meanwhile would be writing into it.
    public const string Name = "SlowDisk";
}

/// <summary>
/// A disk another process saturates must not stop the daemon answering. Reported on a tablet:
/// "another process was hammering disk and the beagleterm ui was unresponsive". The daemon's log
/// used to write and flush every line on the caller's thread inside one process-wide lock, so a
/// flush that took seconds held every thread that logged — activity transitions, prompt closes,
/// dispatch faults — and the requests they were serving.
///
/// <para>
/// The slow disk is a stream whose writes block until the test lets them go: deterministic, no
/// real load (the rule is no artificial load tests). Each assertion is an outcome only the
/// asynchronous writer can produce — a reply that arrives WHILE the write is still blocked —
/// not a timing upper bound on a machine that may be busy.
/// </para>
/// </summary>
[Collection(SlowDiskCollection.Name)]
public class SlowDiskTests(ITestOutputHelper output)
{
    /// <summary>A stream whose every write and flush waits until <see cref="Release"/>.</summary>
    private sealed class StalledStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly ManualResetEventSlim _gate = new(false);
        public readonly ManualResetEventSlim WriteEntered = new(false);

        public void Release() => _gate.Set();
        public bool IsReleased => _gate.IsSet;

        public string Text
        {
            get { lock (_inner) return Encoding.UTF8.GetString(_inner.ToArray()); }
        }

        private void Stall()
        {
            WriteEntered.Set();
            // Bounded so a broken test fails rather than hanging the run (R4).
            _gate.Wait(TestTimeouts.Hang);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Stall();
            lock (_inner) _inner.Write(buffer, offset, count);
        }

        public override void Flush() => Stall();
        public override bool CanRead => false;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length { get { lock (_inner) return _inner.Length; } }
        public override long Position { get { lock (_inner) return _inner.Position; } set { lock (_inner) _inner.Position = value; } }
        public override long Seek(long offset, SeekOrigin origin) { lock (_inner) return _inner.Seek(offset, origin); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Fact]
    public async Task TheDaemonAnswersWhileItsLogCannotBeWritten()
    {
        await using var h = await Harness.CreateAsync();

        // Every request logs, standing in for the handlers that do (activity transitions, prompt
        // closes, dispatch faults): the question is whether a stalled log write holds a reply.
        h.Server.DispatchFaultHookForTest = request =>
        {
            ServerLog.Log($"handling {request.Method}");
            return Task.CompletedTask;
        };

        var disk = new StalledStream();
        using (ServerLog.UseStreamForTests(() => disk))
        {
            try
            {
                // Off the test thread: with a synchronous log this call is the one that stalls.
                _ = Task.Run(() => ServerLog.Log("first write: the disk stalls here"));
                Assert.True(disk.WriteEntered.Wait(TestTimeouts.Hang), "the log never reached its stream");

                var latencies = new List<double>();
                for (var i = 0; i < 20; i++)
                {
                    var sw = Stopwatch.StartNew();
                    var reply = h.Bridge.SendRequestAsync("health");
                    var done = await Task.WhenAny(reply, Task.Delay(TimeSpan.FromSeconds(10)));
                    Assert.True(done == reply,
                        $"request {i} was not answered while the log's disk was stalled — a log write is " +
                        "holding the request that logged, which is how a disk another process saturates " +
                        "froze the window");
                    Assert.False((await reply).IsError);
                    latencies.Add(sw.Elapsed.TotalMilliseconds);
                }

                // The outcome that proves the mechanism: every reply arrived while the write was blocked.
                Assert.False(disk.IsReleased);
                latencies.Sort();
                output.WriteLine(
                    $"health while the log write is blocked: median {latencies[latencies.Count / 2]:F1} ms, " +
                    $"max {latencies[^1]:F1} ms over {latencies.Count} requests");
            }
            finally
            {
                disk.Release();
            }

            Assert.True(ServerLog.Flush(TestTimeouts.Hang), "the log did not drain once the disk came back: " + ServerLog.StateForTests);
            Assert.Contains("handling health", disk.Text);
        }
    }

    [Fact]
    public async Task LogReturnsAtOnceAndKeepsItsLinesInOrderOnceTheDiskComesBack()
    {
        var disk = new StalledStream();
        using (ServerLog.UseStreamForTests(() => disk))
        {
            try
            {
                ServerLog.Log("line 0");
                Assert.True(disk.WriteEntered.Wait(TestTimeouts.Hang));

                // The writer is now stuck inside a write. These must all return regardless.
                var logged = Task.Run(() =>
                {
                    for (var i = 1; i <= 100; i++) ServerLog.Log($"line {i}");
                });
                var finished = await Task.WhenAny(logged, Task.Delay(TimeSpan.FromSeconds(10)));
                Assert.True(finished == logged, "ServerLog.Log blocked behind a stalled write");
                Assert.False(disk.IsReleased);

                // A bounded flush (what shutdown and a crash use) gives up rather than hanging.
                Assert.False(ServerLog.Flush(TimeSpan.FromMilliseconds(200)));
            }
            finally
            {
                disk.Release();
            }

            Assert.True(ServerLog.Flush(TestTimeouts.Hang), ServerLog.StateForTests);
            var text = disk.Text;
            var last = -1;
            for (var i = 0; i <= 100; i++)
            {
                var at = text.IndexOf($"] line {i}{Environment.NewLine}", StringComparison.Ordinal);
                Assert.True(at > last, $"line {i} missing or out of order");
                last = at;
            }
        }
    }

    [Fact]
    public void AnOverflowingQueueDropsLinesAndSaysHowMany()
    {
        var disk = new StalledStream();
        var total = ServerLog.QueueCapacity + 500;
        using (ServerLog.UseStreamForTests(() => disk))
        {
            try
            {
                ServerLog.Log("overflow-0");
                Assert.True(disk.WriteEntered.Wait(TestTimeouts.Hang));
                for (var i = 1; i < total; i++) ServerLog.Log($"overflow-{i}");
            }
            finally
            {
                disk.Release();
            }

            Assert.True(ServerLog.Flush(TestTimeouts.Hang), ServerLog.StateForTests);
            var text = disk.Text;
            var written = Regex.Matches(text, @"\] overflow-\d+").Count;
            var note = Regex.Match(text, @"\[LogQueue\] (\d+) line\(s\) dropped");
            Assert.True(note.Success, "lines were dropped without a note saying so");
            Assert.Equal(total, written + int.Parse(note.Groups[1].Value));
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public required BeagleTerm.SessionServer.SessionServer Server { get; init; }
        public required SessionBridge Bridge { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required IDisposable[] Disposables { get; init; }

        public static async Task<Harness> CreateAsync()
        {
            var serverToClientPipe = new AnonymousPipeServerStream(PipeDirection.Out);
            var serverToClientRead = new AnonymousPipeClientStream(
                PipeDirection.In, serverToClientPipe.ClientSafePipeHandle);
            var clientToServerPipe = new AnonymousPipeServerStream(PipeDirection.In);
            var clientToServerWrite = new AnonymousPipeClientStream(
                PipeDirection.Out, clientToServerPipe.ClientSafePipeHandle);

            var serverClient = new ServerClient(
                new StreamReader(clientToServerPipe),
                new StreamWriter(serverToClientPipe) { AutoFlush = true });

            var bridge = new SessionBridge(
                new StreamReader(serverToClientRead),
                new StreamWriter(clientToServerWrite) { AutoFlush = true },
                "in-process");
            bridge.StartReading();

            var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
            var cts = new CancellationTokenSource();
            _ = server.HandleStreamClientAsync(serverClient, cts.Token);

            var auth = await bridge.SendRequestAsync("auth", new { key = server.AuthKey });
            Assert.False(auth.IsError, "in-process auth failed");

            return new Harness
            {
                Server = server,
                Bridge = bridge,
                Cts = cts,
                Disposables = [serverToClientPipe, serverToClientRead, clientToServerPipe, clientToServerWrite],
            };
        }

        public async ValueTask DisposeAsync()
        {
            await Cts.CancelAsync();
            Bridge.Dispose();
            await Server.DisposeAsync();
            foreach (var d in Disposables) { try { d.Dispose(); } catch { } }
            Cts.Dispose();
        }
    }
}
