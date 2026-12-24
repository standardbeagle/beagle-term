using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The heartbeat of a request in flight. Nearly every request ends before the first tick, so ending it early must
/// cost nothing: it used to be an exception thrown and caught, a dozen a second on an idle daemon with a window.
/// </summary>
public sealed class RequestProgressTests
{
    private static readonly AsyncLocal<bool> s_mine = new();

    private static (ServerClient Client, MemoryStream Sent) Client()
    {
        var sink = new MemoryStream();
        return (new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true }), sink);
    }

    private static JsonRpcRequest Request(int id) => new(id, "demo.work", null);

    [Fact]
    public async Task ARequestThatEndsBeforeTheFirstTick_ThrowsNothing_AndSaysNothing()
    {
        var thrown = new ConcurrentQueue<Exception>();
        void Note(object? _, FirstChanceExceptionEventArgs e) { if (s_mine.Value) thrown.Enqueue(e.Exception); }
        var (client, sent) = Client();
        s_mine.Value = true; // follows this test's own work, whatever thread it runs on
        AppDomain.CurrentDomain.FirstChanceException += Note;
        try
        {
            for (var i = 0; i < 20; i++)
                await using (RequestProgress.Begin(client, Request(i), CancellationToken.None)) await Task.Yield();
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= Note; }

        Assert.Empty(thrown);
        Assert.Equal(0, sent.Length);
    }

    [Fact]
    public async Task ASlowRequest_StillTicks_AndStopsWhenItEnds()
    {
        var (client, sent) = Client();
        await using (RequestProgress.Begin(client, Request(7), CancellationToken.None))
            await EventWaiters.WaitForConditionAsync(() => sent.Length > 0, TestTimeouts.Hang);

        var after = sent.Length;
        using var line = JsonDocument.Parse(Encoding.UTF8.GetString(sent.ToArray()).Split('\n')[0]);
        Assert.Equal("$/progress", line.RootElement.GetProperty("method").GetString());
        Assert.Equal(7, line.RootElement.GetProperty("params").GetProperty("id").GetInt32());
        await Task.Delay(50);
        Assert.Equal(after, sent.Length);
    }

    [Fact]
    public async Task AConnectionThatEnds_EndsTheHeartbeat()
    {
        using var gone = new CancellationTokenSource();
        var (client, _) = Client();
        var progress = RequestProgress.Begin(client, Request(1), gone.Token)!;
        await gone.CancelAsync();
        await progress.DisposeAsync().AsTask().WaitAsync(TestTimeouts.Hang);
    }
}
