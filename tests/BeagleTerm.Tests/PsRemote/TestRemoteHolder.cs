using System.Diagnostics;
using System.Management.Automation;
using System.Security;
using System.Text.Json.Nodes;
using BeagleTerm.Pty.Transport;
using BeagleTerm.PtyHost;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.SessionServer.RemoteTerminals;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>A holder of remote terminals that runs in this process, over its real pipe; the other computer is <see cref="FakeRemoteTarget"/>.</summary>
internal sealed class TestRemoteHolder : IAsyncDisposable
{
    internal const string Password = "not-a-real-password-71";

    private readonly PsRemoteTransportConfig _config;
    private readonly RemoteTerminalSource _source;
    private readonly BoundedLineLog _log;

    public ShortSocketDir Temp { get; } = ShortSocketDir.Create("rhold");
    public FakeRemoteTarget Target { get; } = new();
    public List<PSCredential?> Dialled { get; } = [];
    public List<bool> Agreed { get; } = [];
    private readonly Lazy<Task> _running;
    private readonly BusyUntilServed _awaited;

    /// <summary>
    /// Ends when the holder does: it has no terminal and no session server. It starts with the first session server
    /// (<see cref="ServerAsync"/>) and is not idle before that one has connected: a holder leaves after a second here, and on a
    /// loaded computer the connecting took longer.
    /// </summary>
    public Task Running => _running.Value;
    public string Pipe => OperatingSystem.IsWindows() ? "bprt-test-" + Path.GetFileName(Path.GetDirectoryName(Temp.Path)) : Path.Combine(Temp.Path, "p");
    public string LogFile => Path.Combine(Temp.Path, "log");

    public TestRemoteHolder(PsRemoteTransportConfig config)
    {
        _config = config;
        _log = new BoundedLineLog(LogFile, "test", 1, 1);
        _source = new RemoteTerminalSource(RemoteHolderKey.For(config, "user"), _log.Write, (_, credential, mayCompile) =>
        {
            Dialled.Add(credential);
            Agreed.Add(mayCompile);
            return Target;
        });
        _awaited = new BusyUntilServed(_source);
        _running = new Lazy<Task>(() =>
            new PtyHostServer(Pipe, _log, TimeSpan.FromSeconds(1), PtyHostProtocol.Version, RemoteHolderMain.Features, source: _awaited).RunAsync());
    }

    public static PSCredential Credential()
    {
        var password = new SecureString();
        foreach (var c in Password) password.AppendChar(c);
        return new PSCredential("user", password);
    }

    public async Task<PtyHostClient> ServerAsync()
    {
        _ = Running;
        var server = await PtyHostClient.ConnectAsync(Pipe, TestTimeouts.Hang, CancellationToken.None) ?? throw new IOException("no holder");
        _awaited.Served = true;
        return server;
    }

    public async Task<(PtyHostClient, HostPtyConnection)> OpenAsync()
    {
        var server = await ServerAsync();
        await RemoteHolderLauncher.OpenConnectionAsync(server, _config, Credential(), mayCompile: false, CancellationToken.None);
        return (server, await server.SpawnAsync(Options, CancellationToken.None, ownEnvironment: false));
    }

    public static PtyOptions Options => new() { App = "cmd.exe", CommandLine = [], Cwd = "", Cols = 80, Rows = 24 };

    public async ValueTask DisposeAsync()
    {
        // With no terminal and no session server it ends by itself, also when none ever came.
        _awaited.Served = true;
        (Target.Hold, Target.Broken) = (null, false);
        foreach (var id in Target.Terminals.Keys.ToList()) await Target.KillAsync(id, CancellationToken.None);
        if (_running.IsValueCreated && await ConnectWhileItRunsAsync() is { } last)
            await using (last)
            {
                foreach (var s in await last.ListAsync(CancellationToken.None))
                    last.SendControl(new JsonObject { ["op"] = "close", ["session"] = s.Session });
                await last.ListAsync(CancellationToken.None); // answered after them: leaving at once would take them back
            }
        if (_running.IsValueCreated) await Running.WaitAsync(TestTimeouts.Hang);
        await _source.DisposeAsync();
        _log.Dispose();
        Temp.Dispose();
    }

    /// <summary>
    /// Null only when the holder has ended. One that merely takes long to answer still has its terminals: without a session server
    /// that closes them it never ends.
    /// </summary>
    private async Task<PtyHostClient?> ConnectWhileItRunsAsync()
    {
        var waited = Stopwatch.StartNew();
        while (!Running.IsCompleted)
        {
            if (await PtyHostClient.ConnectAsync(Pipe, TimeSpan.FromSeconds(1), CancellationToken.None) is { } server) return server;
            if (waited.Elapsed > TestTimeouts.Hang) throw new TimeoutException("the test's holder runs and takes no session server");
        }
        return null;
    }

    /// <summary>The source, busy until the first session server has connected, so the holder does not count as idle before.</summary>
    private sealed class BusyUntilServed(ITerminalSource source) : ITerminalSource
    {
        private volatile bool _served;

        public bool Served { set => _served = value; }
        public bool Busy => !_served || source.Busy;
        public int MaxTerminals => source.MaxTerminals;
        public Task<IPtyConnection> OpenAsync(PtyOptions options, CancellationToken ct) => source.OpenAsync(options, ct);
        public Task<JsonObject?> AskAsync(string op, JsonObject message, CancellationToken ct) => source.AskAsync(op, message, ct);
    }
}
