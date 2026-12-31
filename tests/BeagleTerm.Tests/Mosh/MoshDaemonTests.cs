using System.Net;
using System.Text;
using System.Text.Json;
using BeagleTerm.Mosh;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Mosh;

/// <summary>
/// <c>sm.connect</c> and <c>process.spawn</c> for a Mosh host, on a real session server: what a window has to bring, what it gets
/// back when it comes again, and where the key must not be.
/// </summary>
public sealed class MoshDaemonTests
{
    private const string Uri = "mosh://dev@devbox";

    [Fact]
    public async Task A_first_connect_asks_for_a_server_and_the_first_terminal_is_the_one_it_started()
    {
        using var host = new LoopbackMoshHost();
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            string sm, process;
            await using (var window = await DaemonWireClient.ConnectAsync(server))
            {
                var asked = await window.RequestAsync("sm.connect", new { connectionKind = "mosh", connectionUri = Uri, sessionKey = "tab-1" });
                Assert.Equal(JsonRpcProtocol.MoshStartRequired, asked.GetProperty("error").GetProperty("code").GetInt32());

                sm = Result(await window.RequestAsync("sm.connect", Connect(host))).GetProperty("sessionManagerId").GetString()!;
                process = Result(await SpawnAsync(window, sm)).GetProperty("processId").GetString()!;
                await window.RequestAsync("process.input", new { processId = process, data = Convert.ToBase64String("ls\r"u8.ToArray()) });
                await UntilAsync(() => host.Typed == "ls\r");
                Assert.Equal((100, 30), host.Size);

                // Another terminal needs a server of its own.
                var second = await SpawnAsync(window, sm);
                Assert.Equal(JsonRpcProtocol.MoshStartRequired, second.GetProperty("error").GetProperty("code").GetInt32());
            }

            // The window went and comes again: the same session, and nothing is asked for.
            await using (var again = await DaemonWireClient.ConnectAsync(server))
            {
                var back = Result(await again.RequestAsync("sm.connect", new { connectionKind = "mosh", connectionUri = Uri, sessionKey = "tab-1" }));
                Assert.Equal((sm, true), (back.GetProperty("sessionManagerId").GetString(), back.GetProperty("reattached").GetBoolean()));
                Assert.False(host.Ended);
                await again.RequestAsync("process.kill", new { processId = process });
                await UntilAsync(() => host.Ended);
            }
            await AssertKeyIsNowhereAsync(host.Key, server.IsolatedStateRootForTests!);
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact]
    public async Task A_line_runs_on_the_server_started_for_it()
    {
        using LoopbackMoshHost first = new(), second = new();
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var window = await DaemonWireClient.ConnectAsync(server);
            var sm = Result(await window.RequestAsync("sm.connect", Connect(first))).GetProperty("sessionManagerId").GetString()!;
            using var start = second.Start();
            Result(await window.RequestAsync("process.spawn", new
            {
                sessionManagerId = sm, command = "htop", cols = 80, rows = 24, remote = new Dictionary<string, object?> { [MoshStart.Param] = start.ToParams() },
            }));
            Assert.True(second.Heard > 0);
            Assert.False(first.Ended); // still there for the shell the user came for
        }
        finally { await server.DisposeAsync(); }
    }

    [Theory]
    [InlineData("""{ "port": 0, "addresses": ["127.0.0.1"], "key": "AAAAAAAAAAAAAAAAAAAAAA==" }""")]
    [InlineData("""{ "port": 60001, "addresses": [], "key": "AAAAAAAAAAAAAAAAAAAAAA==" }""")]
    [InlineData("""{ "port": 60001, "addresses": ["not an address"], "key": "AAAAAAAAAAAAAAAAAAAAAA==" }""")]
    [InlineData("""{ "port": 60001, "addresses": ["127.0.0.1"], "key": "AAAA" }""")]
    [InlineData("""{ "port": 60001, "addresses": ["127.0.0.1"], "key": 7 }""")]
    [InlineData("""{ "port": 60001, "addresses": ["127.0.0.1"] }""")]
    [InlineData("""{ "port": 60001, "addresses": ["255.255.255.255"], "key": "AAAAAAAAAAAAAAAAAAAAAA==" }""")]
    [InlineData("""{ "port": 60001, "addresses": ["::ffff:224.0.0.1"], "key": "AAAAAAAAAAAAAAAAAAAAAA==" }""")]
    [InlineData("""{ "port": 60001, "addresses": ["0.0.0.0"], "key": "AAAAAAAAAAAAAAAAAAAAAA==" }""")]
    [InlineData("\"mosh\"")]
    public void A_start_that_is_none_is_not_taken(string json) => Assert.Null(MoshStart.Read(JsonDocument.Parse(json).RootElement));

    [Fact]
    public void A_start_comes_through_the_bridge_whole_shows_no_key_and_is_wiped()
    {
        var key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var start = new MoshStart([new IPEndPoint(IPAddress.Loopback, 60001), new IPEndPoint(IPAddress.IPv6Loopback, 60001)], key);
        using var read = MoshStart.Read(JsonSerializer.SerializeToElement(start.ToParams()))!;
        Assert.Equal(start.Hosts, read.Hosts);
        Assert.Equal(key, read.Key);
        Assert.DoesNotContain(Convert.ToBase64String(key), start.ToString());
        start.Dispose();
        Assert.All(key, b => Assert.Equal(0, b));
    }

    private static object Connect(LoopbackMoshHost host)
    {
        using var start = host.Start();
        return JsonSerializer.SerializeToElement(new { connectionKind = "mosh", connectionUri = Uri, sessionKey = "tab-1", mosh = start.ToParams() });
    }

    private static Task<JsonElement> SpawnAsync(DaemonWireClient window, string sm) =>
        window.RequestAsync("process.spawn", new { sessionManagerId = sm, cols = 100, rows = 30, remote = new { } });

    private static JsonElement Result(JsonElement reply)
    {
        Assert.False(reply.TryGetProperty("error", out var error), error.ToString());
        return reply.GetProperty("result");
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        using var hang = TestTimeouts.HangToken();
        while (!done()) await Task.Delay(20, hang.Token);
    }

    /// <summary>
    /// Neither as mosh-server prints it, nor as JSON has it, nor as it is. The server is still running: SQLite removes its
    /// -wal and -shm files when the last connection closes, and what the -wal held is then in the database, which may have
    /// been read before. On Windows a file cannot be read either while SQLite holds a part of it for a write. So a file that
    /// went, shrank or was locked under the scan starts the whole scan again; it is never skipped.
    /// </summary>
    private static async Task AssertKeyIsNowhereAsync(byte[] key, string folder)
    {
        using var hang = TestTimeouts.HangToken();
        while (true)
        {
            try
            {
                AssertNoFileHolds(key, folder);
                return;
            }
            catch (Exception e) when (e is FileNotFoundException or EndOfStreamException || Array.IndexOf(HeldByAnother, e.HResult) >= 0)
            {
                await Task.Delay(20, hang.Token);
            }
        }
    }

    /// <summary>ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION, and EWOULDBLOCK on Linux and macOS: a lock file the daemon holds for a moment.</summary>
    private static readonly int[] HeldByAnother = [unchecked((int)0x80070020), unchecked((int)0x80070021), 11, 35];

    private static void AssertNoFileHolds(byte[] key, string folder)
    {
        var text = Convert.ToBase64String(key).TrimEnd('=');
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            Assert.True(bytes.AsSpan().IndexOf(key) < 0 && bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(text)) < 0, $"{Path.GetFileName(file)} holds the key");
        }
    }
}
