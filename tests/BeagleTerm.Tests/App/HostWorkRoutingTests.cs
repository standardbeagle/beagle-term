using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.Transfers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A <c>psremote://</c> tab's commands run on the server; the session server that carries them is this computer's. A
/// path of the server handed to that session server is a path on THIS disk: the file tree showed local folders and a
/// save overwrote the local file of the same name. Everything the window opens by path for such a tab is refused,
/// naming the server, and nothing reaches the local session server. Hosts with their own session server are unchanged.
/// </summary>
public sealed class HostWorkRoutingTests : IDisposable
{
    private const string PsRemote = "psremote://ops@srv01?transport=wsman";
    private const string Wsl = "wsl://Ubuntu";
    private const string Sm = "sm-tab-0001";

    private readonly FakeBridgeManager _workspace = new();
    private readonly FakeBridgeManager _wsl = new();
    private readonly FakeBridgeManager _local = new();
    private readonly RecordingTransport _transport = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();
    private readonly SessionContextManager _contexts;
    private readonly SessionTransportRegistry _registry = new();
    private readonly SessionManagerBridgeResolver _resolver;
    private readonly ProcessHandler _processes;

    public HostWorkRoutingTests()
    {
        var bridges = new BridgeManagerSet(_workspace, _wsl, _local);
        _contexts = new SessionContextManager(bridges, null);
        _resolver = new SessionManagerBridgeResolver(_local, new TransportResolver(bridges), _registry);
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        void Route(string type, Func<JsonElement, Task> handler) => _routes[type] = handler;
        new FileMessageHandler(sender, _contexts).Register(Route);
        new FileTreeMessageHandler(sender, _contexts, _resolver).Register(Route);
        new GitMessageHandler(sender, _contexts).Register(Route);
        new DbMessageHandler(sender, _contexts).Register(Route);
        new HttpClientMessageHandler(sender, _contexts, _resolver).Register(Route);
        new ModuleMessageHandler(sender, _resolver).Register(Route);
        new ProjectMessageHandler(sender, new BridgeRequestPipeline(_resolver, (_, _) => { }, "test"), () => null).Register(Route);
        _processes = new ProcessHandler(sender, _local, _registry, new TransportResolver(bridges));
        _processes.Register(Route);
        new FileTransferHandler(sender, _resolver, () => null, () => "unused").Register(Route);
    }

    public void Dispose()
    {
        _processes.Dispose();
        _contexts.Dispose();
    }

    private void Connect(string uri, bool withContext = true)
    {
        var config = TransportConfig.Parse(uri)!;
        _registry.Register(Sm, config);
        if (withContext) _contexts.RegisterBridgeSession(Sm, config);
    }

    private async Task<string> SendAsync(string type, string fields)
    {
        using var doc = JsonDocument.Parse($$"""{"sessionManagerId":"{{Sm}}","correlationId":"c1",{{fields}}}""");
        await _routes[type](doc.RootElement.Clone()).WaitAsync(TestTimeouts.Hang);
        return Assert.Single(_transport.All());
    }

    /// <summary>What went to this computer's session server, but for the questions about the runspace itself.</summary>
    private string[] LocalWork() => [.. _local.Bridge.SentRequests.Select(r => r.Method).Where(m => !m.StartsWith("sm.", StringComparison.Ordinal))];

    public static TheoryData<string, string> Requests => new()
    {
        { "file:read", """ "path":"C:\\app\\web.config" """ },
        { "file:write", """ "path":"C:\\app\\web.config","content":"x" """ },
        { "filetree:list", """ "path":"C:\\app","depth":1 """ },
        { "filetree:stat", """ "path":"C:\\app" """ },
        { "git:statusRefresh", """ "cwd":"C:\\app" """ },
        { "git:branch:create", """ "cwd":"C:\\app","name":"x" """ },
        { "db:connect", """ "provider":"sqlite","connectionString":"Data Source=C:\\app\\a.db" """ },
        { "files:list", """ "path":"C:\\app" """ },
        { "files:complete", """ "cwd":"C:\\app","query":"web" """ },
        { "files:read", """ "path":"C:\\app\\web.config" """ },
        { "files:write", """ "path":"C:\\app\\web.config","content":"x","expectedVersion":"v1" """ },
        { "files:locate", """ "path":"." """ },
        { "files:download", """ "path":"C:\\app\\web.config" """ },
        { "process:resolve-path", """ "path":"~/app" """ },
        { "project:identify", """ "paths":["C:\\app"] """ },
        { "project:pin", """ "path":"C:\\app" """ },
        { "modules:install", """ "name":"Pester","version":"5.6.1" """ },
        { "modules:update", """ "name":"Pester" """ },
        { "modules:remove", """ "name":"Pester","version":"5.6.1","path":"C:\\Users\\ops\\Pester\\5.6.1" """ },
        { "files:uploadBegin", """ "name":"a.txt","size":1 """ },
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task ARemotingTabsPath_IsRefused_NamingTheServer_AndNeverOpenedHere(string type, string fields)
    {
        Connect(PsRemote);

        var reply = await SendAsync(type, fields);

        Assert.Empty(LocalWork());
        Assert.DoesNotContain(_local.Bridge.SentRequests, r => r.Method.StartsWith("sm.modules.", StringComparison.Ordinal));
        Assert.Contains("srv01", reply, StringComparison.Ordinal);
        Assert.Contains("nothing on this computer was used", reply, StringComparison.Ordinal);
        Assert.Contains("\"c1\"", reply, StringComparison.Ordinal);
    }

    /// <summary>A manager the window knows with no session context (a tile's) takes the tree's second way to a bridge.</summary>
    [Fact]
    public async Task ARemotingManagerWithNoContext_IsRefusedToo()
    {
        Connect(PsRemote, withContext: false);

        var reply = await SendAsync("filetree:list", """ "path":"C:\\app","depth":1 """);

        Assert.Empty(LocalWork());
        Assert.Contains("srv01", reply, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("file:read", "file.read")]
    [InlineData("filetree:list", "filetree.list")]
    [InlineData("files:read", "file.read")]
    public async Task AHostWithItsOwnSessionServer_IsAskedAsBefore(string type, string rpc)
    {
        Connect(Wsl);

        await SendAsync(type, """ "path":"/srv/a.txt","depth":1 """);

        Assert.Contains(_wsl.Bridge.SentRequests, r => r.Method == rpc);
        Assert.Empty(_local.Bridge.SentRequests);
    }

    [Fact]
    public async Task ADownloadThroughTheWebHost_IsRefused_NamingTheServer()
    {
        Connect(PsRemote);

        var refused = await Assert.ThrowsAsync<FileDownloadException>(() =>
            new HostFileSource(_resolver).OpenAsync(new DownloadTarget(@"C:\app\web.config", null, Sm), CancellationToken.None))
            .WaitAsync(TestTimeouts.Hang);

        Assert.Empty(LocalWork());
        Assert.Contains("srv01", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TreesAgentsAndProcesses_OfARemotingTab_NeverStartHere()
    {
        Connect(PsRemote);
        var context = Assert.IsType<BridgeSessionContext>(_contexts.TryGetContext(Sm));

        foreach (var work in new Func<Task>[]
        {
            () => context.UploadTreeAsync([@"C:\mine"], @"C:\app", null),
            () => context.Agents.CreateAcpSessionAsync("a1", "c1", "agent", @"C:\app", null),
            () => context.Agents.ListAcpAgentsAsync(@"C:\app"),
        })
            Assert.Contains("srv01", (await Assert.ThrowsAnyAsync<Exception>(work).WaitAsync(TestTimeouts.Hang)).Message, StringComparison.Ordinal);
        var ran = await context.RunProcessAsync("git", "status", @"C:\app").WaitAsync(TestTimeouts.Hang);

        Assert.Equal(-1, ran.ExitCode);
        Assert.Empty(LocalWork());
        // A chat that already runs is addressed by its id: restore must still find it.
        await context.Agents.ListAcpSessionsAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(["acp.list"], LocalWork());
    }

    /// <summary>
    /// The window had lost track of the host (its backend restarted), so the daemon is what refuses. The code must reach
    /// the caller: <c>/claude --cwd</c> starts in the path as typed, on this computer, for any other failure.
    /// </summary>
    [Fact]
    public async Task TheDaemonsOwnRefusal_KeepsItsCode()
    {
        using var data = JsonDocument.Parse($$"""{"code":"{{HostWorkUnavailableException.Code}}"}""");
        _local.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1, null,
            new JsonRpcError(JsonRpcProtocol.InvalidParams, "srv01 only runs commands", data.RootElement.Clone())));

        var reply = await SendAsync("process:resolve-path", """ "path":"C:\\app" """);

        Assert.Contains("srv01 only runs commands", reply, StringComparison.Ordinal);
        Assert.Contains($"\"code\":\"{HostWorkUnavailableException.Code}\"", reply, StringComparison.Ordinal);
    }

    /// <summary>The runspace's bridge has one user. A new feature that opens a path takes <c>GetHostBridgeAsync</c>.</summary>
    [Fact]
    public void OnlyTheRunspaceProxy_UsesTheRunspacesBridge()
    {
        var src = Path.Combine(RepoRoot(), "src");
        var users = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains(".GetSessionBridgeAsync(", StringComparison.Ordinal))
            .Select(Path.GetFileName);
        Assert.Equal(["SessionRuntimeProxy.cs"], users);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("The repository is not above the test assembly");
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public string[] All() => [.. _messages];
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
