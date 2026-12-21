using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The socket, not the discovery file, says who serves it.
///
/// <para>
/// On a Windows tablet (2026-12-09) a live upgrade's successor served the local socket while
/// <c>local-server.info</c> named no live daemon. Every reader took that for "no daemon": the window started a
/// daemon every ~13s (each refused the bind: "Another BeagleTerm session server is already listening"), gave up with
/// "Unverifiable: pid unknown", and the next install's <c>--stop-local --live-first --only-pids</c> printed "No running
/// local session daemon" and then killed the daemon it had kept running for the upgrade. These pin the three repairs:
/// a reader asks the socket, the daemon re-publishes an entry that names anyone else, and the write gets through a
/// reader holding the file.
/// </para>
/// </summary>
[Collection("LocalServerDiscoveryNamespace")]
public class LocalServerDiscoverySocketFallbackTests : IDisposable
{
    private readonly string? _priorUid = Environment.GetEnvironmentVariable("UID");
    private readonly string? _priorXdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
    private readonly List<string> _createdDirs = [];

    public LocalServerDiscoverySocketFallbackTests()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
        Environment.SetEnvironmentVariable("UID", $"test-{Guid.NewGuid():N}"[..16]);
        var dir = Path.GetDirectoryName(LocalServerDiscovery.FilePath)!;
        // Private, as the daemon makes it: discovery reads nothing from a directory others could have planted.
        Assert.True(PrivateDirectory.TryEnsure(dir));
        _createdDirs.Add(dir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("UID", _priorUid);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _priorXdg);
        foreach (var dir in _createdDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>An entry naming a daemon that is gone (an exited process): what the upgrade left behind.</summary>
    private static int WriteEntryForAGoneDaemon()
    {
        using var gone = Process.Start(OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c exit 0") { UseShellExecute = false, CreateNoWindow = true }
            : new ProcessStartInfo("/bin/true") { UseShellExecute = false })!;
        Assert.True(gone.WaitForExit(TestTimeouts.Hang));
        File.WriteAllText(LocalServerDiscovery.FilePath,
            $"{LocalServerDiscovery.SocketPath}\n{gone.Id}\n{DateTime.UtcNow.AddHours(-1).Ticks}");
        return gone.Id;
    }

    [Fact]
    public async Task AReaderFindsTheDaemonServingTheSocket_WhenTheEntryNamesOneThatIsGone()
    {
        WriteEntryForAGoneDaemon();
        await using var daemon = FakeDaemon.Serve(LocalServerDiscovery.SocketPath, Environment.ProcessId);

        Assert.Null(LocalServerDiscovery.ReadLive());

        var found = LocalServerDiscovery.ReadLiveOrAsk();
        Assert.NotNull(found);
        Assert.Equal(Environment.ProcessId, found!.Pid);
        Assert.Equal(LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId), found.StartTimeUtcTicks);

        // What --stop-local --live-first --only-pids <pid> looks through: it must see the daemon, or the installer
        // concludes there is none and the daemon it kept is never upgraded.
        Assert.Contains(LocalServerDiscovery.FindAll(), d => d.Endpoint.Pid == Environment.ProcessId);
    }

    [Fact]
    public async Task AReaderFindsTheDaemonServingTheSocket_WhenThereIsNoEntryAtAll()
    {
        await using var daemon = FakeDaemon.Serve(LocalServerDiscovery.SocketPath, Environment.ProcessId);

        Assert.False(File.Exists(LocalServerDiscovery.FilePath));
        Assert.Equal(Environment.ProcessId, LocalServerDiscovery.ReadLiveOrAsk()?.Pid);
    }

    [Fact]
    public void NothingListening_IsNoDaemon()
    {
        WriteEntryForAGoneDaemon();

        Assert.Null(LocalServerDiscovery.ReadLiveOrAsk());
        Assert.Null(LocalServerDiscovery.AskSocket(LocalServerDiscovery.SocketPath));
        Assert.DoesNotContain(LocalServerDiscovery.FindAll(),
            d => string.Equals(Path.GetDirectoryName(LocalServerDiscovery.FilePath), d.Namespace, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A listener that answers with a pid no process has is not taken at its word.</summary>
    [Fact]
    public async Task AnAnswerNamingNoLiveProcess_IsNoDaemon()
    {
        var gone = WriteEntryForAGoneDaemon();
        await using var daemon = FakeDaemon.Serve(LocalServerDiscovery.SocketPath, gone);

        Assert.Null(LocalServerDiscovery.ReadLiveOrAsk());
    }

    /// <summary>
    /// The window's own connect: no entry names the daemon, and it still reaches it — through the socket — instead of
    /// starting another one into a socket that is served.
    /// </summary>
    [Fact]
    public async Task TheWindowAttachesToTheDaemonServingTheSocket_WhenDiscoveryNamesNone()
    {
        WriteEntryForAGoneDaemon();
        await using var daemon = FakeDaemon.Serve(LocalServerDiscovery.SocketPath, Environment.ProcessId);

        using var cts = TestTimeouts.HangToken();
        var bridge = await LocalSessionBridge.TryAttachAsync(cts.Token);

        Assert.NotNull(bridge);
        Assert.Equal(FakeDaemon.InstanceId, bridge!.DaemonInstanceId);
        bridge.Dispose();
    }

    [Fact]
    public void EnsurePublished_RewritesAnEntryThatNamesAnotherProcess_AndThenLeavesItAlone()
    {
        var gone = WriteEntryForAGoneDaemon();

        Assert.Equal(gone, LocalServerDiscovery.EnsurePublished(LocalServerDiscovery.SocketPath));
        var live = LocalServerDiscovery.ReadLive();
        Assert.Equal(Environment.ProcessId, live?.Pid);
        Assert.Equal(LocalServerDiscovery.SocketPath, live?.SocketPath);

        Assert.Null(LocalServerDiscovery.EnsurePublished(LocalServerDiscovery.SocketPath));
    }

    [Fact]
    public void EnsurePublished_WritesAMissingEntry()
    {
        Assert.Equal(-1, LocalServerDiscovery.EnsurePublished(LocalServerDiscovery.SocketPath));
        Assert.Equal(Environment.ProcessId, LocalServerDiscovery.ReadLive()?.Pid);
    }

    /// <summary>
    /// On Windows a rename over a file another process has open without delete sharing fails — and every reader of the
    /// entry opens it so (<see cref="File.ReadAllText(string)"/>). One attempt left the entry naming the donor whenever a
    /// reader was in it at the moment a successor published itself.
    /// </summary>
    [Fact]
    public async Task Write_GetsThroughAReaderHoldingTheEntryOpen()
    {
        WriteEntryForAGoneDaemon();
        var reader = new FileStream(LocalServerDiscovery.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var released = Task.Run(async () => { await Task.Delay(300); reader.Dispose(); });

        LocalServerDiscovery.Write(LocalServerDiscovery.SocketPath);

        await released.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Environment.ProcessId, LocalServerDiscovery.ReadLive()?.Pid);
    }

    /// <summary>A stand-in daemon on a socket: answers every <c>health</c> as a ready local daemon with <paramref name="pid"/>.</summary>
    private sealed class FakeDaemon : IAsyncDisposable
    {
        public const string InstanceId = "fake-successor";
        private readonly Socket _listener;
        private readonly string _path;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _accept;

        private FakeDaemon(string path, int pid)
        {
            _path = path;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path)) File.Delete(path);
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(path));
            _listener.Listen(8);
            _accept = Task.Run(() => AcceptAsync(pid));
        }

        public static FakeDaemon Serve(string path, int pid) => new(path, pid);

        private async Task AcceptAsync(int pid)
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket client;
                try { client = await _listener.AcceptAsync(_cts.Token); }
                catch { return; }
                _ = Task.Run(() => ServeAsync(client, pid));
            }
        }

        private async Task ServeAsync(Socket client, int pid)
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
                        using var doc = JsonDocument.Parse(line);
                        if (!doc.RootElement.TryGetProperty("id", out var id)) continue;
                        var method = doc.RootElement.TryGetProperty("method", out var m) ? m.GetString() : null;
                        object reply = method == "health"
                            ? new { jsonrpc = "2.0", id = id.GetInt32(), result = new { status = "ok", pid, instanceId = InstanceId } }
                            : new { jsonrpc = "2.0", id = id.GetInt32(), result = new { } };
                        await writer.WriteLineAsync(JsonSerializer.Serialize(reply).AsMemory(), _cts.Token);
                    }
                }
                catch { /* the peer went, or the test is over */ }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Dispose();
            try { await _accept.WaitAsync(TestTimeouts.Hang); } catch { }
            try { File.Delete(_path); } catch { }
            _cts.Dispose();
        }
    }
}
