using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A client of the local session server sends nothing to a socket that nothing proves is this user's own.
///
/// <para>The fault: the daemon refuses to bind in a directory that is not private, but its clients took the socket path
/// at its word. Without <c>XDG_RUNTIME_DIR</c> that directory is a predictable name in the shared temp directory
/// (<c>beagle-term-&lt;uid&gt;</c>), so another user who made it first, world-writable, could put a listener there:
/// the <c>--attach</c> relay then handed it the daemon's auth key and every byte of the session, and a discovery
/// reader took its <c>health</c> answer as the daemon's pid.</para>
///
/// <para>Each test serves a stand-in listener in a directory it made with the mode under test; no environment is
/// changed, so the class runs in parallel.</para>
/// </summary>
public sealed class ClientSocketProofTests : IDisposable
{
    private readonly string _root;

    public ClientSocketProofTests()
    {
        // Short and directly under the temp root: a Unix socket path is capped at ~100 bytes.
        _root = Path.Combine(Path.GetTempPath(), "bc" + Guid.NewGuid().ToString("N")[..8]);
        Assert.True(PrivateDirectory.TryEnsure(_root));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Dir(string name, UnixFileMode? mode)
    {
        var dir = Path.Combine(_root, name);
        Assert.True(PrivateDirectory.TryEnsure(dir));
        if (mode is { } m) File.SetUnixFileMode(dir, m);
        return dir;
    }

    private const UnixFileMode WorldWritable = (UnixFileMode)0x1FF; // 0777

    [SkippableFact]
    public async Task AttachRelay_RefusesASocketInADirectoryOthersCanWriteIn_AndNeverSendsTheKey()
    {
        Skip.If(OperatingSystem.IsWindows(), "the planted-directory attack is a Unix shared-temp one");
        var dir = Dir("w", WorldWritable);
        var socketPath = Path.Combine(dir, "s.sock");
        File.WriteAllText(socketPath + ".key", "secret-key");
        await using var listener = Listener.Serve(socketPath);

        var exit = await StdioBridge.RunAsync(socketPath, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, exit);
        Assert.DoesNotContain("secret-key", listener.Received);
    }

    [SkippableFact]
    public async Task DiscoveryAsk_DoesNotTakeAnAnswerFromASocketInADirectoryOthersCanWriteIn()
    {
        Skip.If(OperatingSystem.IsWindows(), "the planted-directory attack is a Unix shared-temp one");
        var socketPath = Path.Combine(Dir("w", WorldWritable), "s.sock");
        await using var listener = Listener.Serve(socketPath);

        Assert.Null(await LocalServerDiscovery.AskSocketAsync(socketPath, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
    }

    [SkippableFact]
    public async Task DiscoveryAsk_StillFindsADaemonInAPrivateDirectory()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix socket modes");
        var socketPath = Path.Combine(Dir("p", null), "s.sock");
        await using var listener = Listener.Serve(socketPath);

        var found = await LocalServerDiscovery.AskSocketAsync(socketPath, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Environment.ProcessId, found?.Pid);
    }

    /// <summary>
    /// A listener that answers <c>health</c> with this process's pid and records every line it was sent, an
    /// <c>auth</c> key included: what a planted socket would do.
    /// </summary>
    private sealed class Listener : IAsyncDisposable
    {
        private readonly Socket _socket;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _accept;
        private readonly StringBuilder _received = new();

        public string Received { get { lock (_received) return _received.ToString(); } }

        private Listener(string path)
        {
            _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _socket.Bind(new UnixDomainSocketEndPoint(path));
            _socket.Listen(8);
            _accept = Task.Run(AcceptAsync);
        }

        public static Listener Serve(string path) => new(path);

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket client;
                try { client = await _socket.AcceptAsync(_cts.Token); }
                catch { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(Socket client)
        {
            using (client)
            {
                try
                {
                    await using var stream = new NetworkStream(client, ownsSocket: false);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                    while (await reader.ReadLineAsync(_cts.Token) is { } line)
                    {
                        lock (_received) _received.AppendLine(line);
                        using var doc = JsonDocument.Parse(line);
                        if (!doc.RootElement.TryGetProperty("id", out var id)) continue;
                        var method = doc.RootElement.TryGetProperty("method", out var m) ? m.GetString() : null;
                        if (method != "health")
                        {
                            // It has what it came for (the key); refusing ends the relay here instead of letting it copy
                            // the test host's own stdin.
                            await writer.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.GetInt32(), error = new { code = -32001, message = "no" } }).AsMemory(), _cts.Token);
                            return;
                        }
                        await writer.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.GetInt32(), result = new { status = "ok", pid = Environment.ProcessId } }).AsMemory(), _cts.Token);
                    }
                }
                catch { /* the peer went, or the test is over */ }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _socket.Dispose();
            try { await _accept.WaitAsync(TestTimeouts.Hang); } catch { }
            _cts.Dispose();
        }
    }
}
