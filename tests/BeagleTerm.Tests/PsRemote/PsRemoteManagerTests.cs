using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PsRemote;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// A psremote:// session manager behind the daemon's own handlers, on a host that is a runspace of this process: what is
/// remembered of the remote session, and what a window is told about it.
/// </summary>
[Collection("PsRunspaceSerial")]
[Trait("Category", "Integration")]
public sealed class PsRemoteManagerTests : IAsyncLifetime
{
    private const string Uri = "psremote://ops@srv01?transport=wsman";
    private const string Key = "pane-1";
    private static readonly string s_indexKey = SessionManagerRegistry.IndexKeyFor(Key, null);

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly FakeRemoteHost _host = new();
    private readonly TestTempDir _temp = TestTempDir.Create("psremote");
    private string _dir => _temp.Path;
    private readonly SmRpcHandler _handler;

    public PsRemoteManagerTests() => _handler = NewServer();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        foreach (var sm in _managers.Values) sm.Dispose();
        _temp.Dispose();
        return Task.CompletedTask;
    }

    private SmRpcHandler NewServer() =>
        new(new SessionManagerRegistry(_managers, new(), new()))
        {
            RemoteLedger = PsRemoteLedger.In(_dir),
            OpenRemote = (config, credential, name, id, ct) =>
                PsRemoteChannel.OpenAsync(config, credential, name, id, _host.Dialer, ct),
        };

    private Guid? Remembered => PsRemoteLedger.In(_dir).Lookup(s_indexKey);

    private sealed class Window
    {
        private readonly MemoryStream _output = new();
        public ServerClient Client { get; }

        public Window() => Client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(Stream.Synchronized(_output), new UTF8Encoding(false)) { AutoFlush = true });

        public JsonElement[] Lines
        {
            get
            {
                byte[] bytes;
                try { bytes = _output.ToArray(); }
                catch (ArgumentException) { return []; }
                var text = Encoding.UTF8.GetString(bytes);
                // Only whole lines: one may be half written.
                return [.. text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonDocument.Parse(line).RootElement.Clone())];
            }
        }

        public JsonElement[] States => [.. Lines.Where(l => l.TryGetProperty("method", out var m)
            && m.GetString() == "sm.connectionState").Select(l => l.GetProperty("params"))];
    }

    private static long s_nextId;

    private async Task<JsonElement> CallAsync(Window window, string method, object payload)
    {
        var id = Interlocked.Increment(ref s_nextId);
        await _handler.HandleAsync(method, window.Client,
            new JsonRpcRequest(id, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);
        var reply = window.Lines.Single(l => l.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt64() == id);
        Assert.True(reply.TryGetProperty("result", out var result), reply.GetRawText());
        return result;
    }

    private Task<JsonElement> ConnectAsync(Window window) => CallAsync(window, "sm.connect",
        new { connectionKind = "psremote", connectionUri = Uri, sessionKey = Key });

    private SessionManagerInstance Manager => Assert.Single(_managers).Value;

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        using var bound = TestTimeouts.HangToken();
        while (!condition())
        {
            Assert.False(bound.IsCancellationRequested, "never: " + what);
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// The session that took a lost one's place is the one a restarted server has to pick up. The record kept the lost
    /// one's id, so the restart opened a third session and left the live one on the host with nobody holding it.
    /// </summary>
    [Fact]
    public async Task ASessionThatReplacedALostOne_IsTheOneRemembered()
    {
        await ConnectAsync(new Window());
        var first = Assert.Single(_host.Opened);
        Assert.Equal(first, Remembered);

        FakeRemoteHost.Drop(Manager.Remote!);
        await UntilAsync(() => _host.Opened.Length == 2 && Remembered != first, "the new session's id is written");

        Assert.Equal(first, Assert.Single(_host.AskedFor));
        Assert.Equal(_host.Opened[1], Remembered);
    }

    /// <summary>The user ended the session: nothing is left on the host to look for.</summary>
    [Fact]
    public async Task ASessionTheUserEnded_IsForgotten()
    {
        var window = new Window();
        await ConnectAsync(window);
        Assert.NotNull(Remembered);

        await CallAsync(window, "sm.stop", new { sessionKey = Key, allProcesses = true });

        Assert.Empty(_managers);
        Assert.Null(Remembered);
    }

    /// <summary>A server started again holds no manager for the tab yet, and the user can end the tab all the same.</summary>
    [Fact]
    public async Task ATabEndedBeforeItWasConnectedAgain_IsForgotten()
    {
        PsRemoteLedger.In(_dir).Record(s_indexKey, Guid.NewGuid());
        var restarted = NewServer();
        var window = new Window();

        await restarted.HandleAsync("sm.stop", window.Client, new JsonRpcRequest(1L, "sm.stop",
            JsonSerializer.SerializeToElement(new { sessionKey = Key, processIds = new[] { Key } })), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Null(Remembered);
    }

    /// <summary>
    /// The URI of a tab opened on one particular session names that session for good. Once it was lost and replaced, the
    /// record names the one that is there, and it goes first.
    /// </summary>
    [Fact]
    public async Task TheRememberedSession_GoesBeforeTheOneTheAddressNames()
    {
        var named = Guid.NewGuid();
        var remembered = Guid.NewGuid();
        var config = (BeagleTerm.Pty.Transport.PsRemoteTransportConfig)
            BeagleTerm.Pty.Transport.TransportConfig.Parse($"{Uri}&session={named:D}")!;

        using var channel = await PsRemoteChannel.OpenAsync(config, null, "x", remembered, _host.Dialer, CancellationToken.None);

        Assert.Equal(remembered, Assert.Single(_host.AskedFor));
        Assert.True(channel.ReplacedLostSession);
        // With nothing recorded the address decides, and a session it names that is not there is an error, never a new one.
        var missing = await Assert.ThrowsAsync<PsRemoteException>(() =>
            PsRemoteChannel.OpenAsync(config, null, "x", null, _host.Dialer, CancellationToken.None));
        Assert.Equal(PsRemoteFailure.SessionNotFound, missing.Reason);
    }

    /// <summary>A tab closed while its link was being brought back: the session that opened a moment later is closed too.</summary>
    [Fact]
    public async Task ASessionOpenedForAChannelAlreadyLetGoOf_IsClosed()
    {
        var config = (BeagleTerm.Pty.Transport.PsRemoteTransportConfig)BeagleTerm.Pty.Transport.TransportConfig.Parse(Uri)!;
        var channel = await PsRemoteChannel.OpenAsync(config, null, "x", null, _host.Dialer, CancellationToken.None);
        channel.Host.GetRunspace().Close();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.Answers = answer.Task;
        var recovering = channel.RecoverAsync(mayReplaceHost: true, CancellationToken.None);

        channel.Dispose();
        answer.SetResult();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => recovering.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(2, _host.Opened.Length);
        Assert.NotEqual(System.Management.Automation.Runspaces.RunspaceState.Opened,
            channel.Host.GetRunspace().RunspaceStateInfo.State);
    }
}
