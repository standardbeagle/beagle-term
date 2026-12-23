using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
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
        public void Kill() { }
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
