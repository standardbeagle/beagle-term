using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

// Deliberately NOT BeagleTerm.Tests.Acp: the fast gate excludes that namespace.
namespace BeagleTerm.Tests.AcpCommand;

/// <summary>
/// D10: how bare <c>/acp</c> picks an agent. <c>BEAGLE_ACP_COMMAND</c> if set; else a picker with this project's last
/// agent preselected; <c>/acp &lt;name&gt;</c> skips the picker. The rule is <see cref="AcpAgentChoice"/>; these pin it
/// without touching the process environment.
/// </summary>
public class AcpAgentChoiceTests
{
    [Fact]
    public void TheMenuOffersTheOfferedAgentsInTheRegistrysOrder()
    {
        var menu = AcpAgentChoice.Menu(lastAgentId: null, envCommand: null);
        Assert.Equal(["copilot", "agy", "opencode", "codex", "cursor"], menu.Agents.Select(a => a.Id));
        Assert.Equal("GitHub Copilot CLI", menu.Agents[0].DisplayName);
        Assert.Contains("npm install -g @github/copilot", menu.Agents[0].InstallHint);
        Assert.DoesNotContain(menu.Agents, a => a.Id is "gemini" or "goose");
    }

    [Fact]
    public void WithNoLastAgent_TheDefaultAgentIsPreselected()
    {
        var menu = AcpAgentChoice.Menu(lastAgentId: null, envCommand: null);
        Assert.Null(menu.LastAgentId);
        Assert.Equal(AcpService.DefaultAgentCommand, menu.Preselect);
        Assert.False(menu.UseEnvCommand);
    }

    [Theory]
    [InlineData("cursor", "cursor")]
    [InlineData("agy", "agy")]
    [InlineData("agent", "cursor")]      // recorded by its executable: the same agent
    [InlineData("gemini", "opencode")]   // a legacy mapping is not offered, so it cannot be preselected
    [InlineData("my-own-agent", "opencode")]
    public void TheProjectsLastAgentIsPreselected_WhenThePickerOffersIt(string last, string preselect)
    {
        var menu = AcpAgentChoice.Menu(last, envCommand: null);
        Assert.Equal(last, menu.LastAgentId);
        Assert.Equal(preselect, menu.Preselect);
    }

    [Fact]
    public void BeagleAcpCommand_WinsOverThePicker()
    {
        var menu = AcpAgentChoice.Menu("cursor", envCommand: "node mock-acp.js");
        Assert.True(menu.UseEnvCommand);
        // A create that names no agent leaves the variable to the service (null), never the last agent.
        Assert.Null(AcpAgentChoice.BareCommand("cursor", envCommand: "node mock-acp.js"));
    }

    [Theory]
    [InlineData("cursor", "cursor")]
    [InlineData("agent", "cursor")]
    [InlineData("gemini", "gemini")]   // known, so a bare create still launches what the project used
    [InlineData("my-own-agent", null)] // unknown: the host's default
    [InlineData(null, null)]
    public void ABareCreate_StartsTheProjectsLastAgent_WhenNoVariableIsSet(string? last, string? expected)
        => Assert.Equal(expected, AcpAgentChoice.BareCommand(last, envCommand: null));

    [Theory]
    [InlineData("copilot", "copilot")]
    [InlineData("cursor", "cursor")]
    [InlineData("/usr/local/bin/codex-acp", "codex")]
    [InlineData("opencode acp --verbose", "opencode")]
    [InlineData("my-agent --serve", null)]   // a CLI the picker cannot offer is not remembered
    public void ARecordedAgentIsTheRegistryEntryTheChatResolvedTo(string command, string? expected)
        => Assert.Equal(expected, AcpAgentChoice.RecordableId(command));

    [Fact]
    public void AHostReplyIsReadDefensively()
    {
        using var doc = JsonDocument.Parse("""
            {"agents":[{"id":"copilot","displayName":"GitHub Copilot CLI","installHint":"npm"},{"displayName":"x"},3],
             "lastAgentId":"cursor","preselect":"cursor","useEnvCommand":false}
            """);
        var menu = RemoteAcpChannel.ParseAgentMenu(doc.RootElement);
        Assert.Equal(["copilot"], menu.Agents.Select(a => a.Id));
        Assert.Equal("npm", menu.Agents[0].InstallHint);
        Assert.Equal("cursor", menu.LastAgentId);
        Assert.Equal("cursor", menu.Preselect);
        Assert.False(menu.UseEnvCommand);

        var empty = RemoteAcpChannel.ParseAgentMenu(null);
        Assert.Empty(empty.Agents);
        Assert.False(empty.UseEnvCommand);
    }
}

/// <summary>The daemon's record of each project's last agent: persisted, bounded, and never fatal.</summary>
public sealed class AcpLastAgentStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagleterm-tests", "acp-last-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* a scanner holding a just-closed file; a stray temp dir is not a finding */ }
    }

    [Fact]
    public void ARecordSurvivesTheDaemon()
    {
        var path = Path.Combine(_root, "acp-agents.db");
        var store = new AcpLastAgentStore(path);
        Assert.True(store.IsPersistent);
        store.Record("origin:github.com/a/b", "copilot");
        store.Record("folder:/tmp/x", "agy");
        store.Record("origin:github.com/a/b", "cursor");

        var reopened = new AcpLastAgentStore(path);
        Assert.Equal("cursor", reopened.Get("origin:github.com/a/b"));
        Assert.Equal("agy", reopened.Get("folder:/tmp/x"));
        Assert.Null(reopened.Get("origin:github.com/other"));
        Assert.Null(reopened.Get(null));
    }

    [Fact]
    public void PastItsCap_TheLeastRecentlyUsedProjectGoes_FromTheFileToo()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var path = Path.Combine(_root, "acp-agents.db");
        var store = new AcpLastAgentStore(path, time, maxEntries: 2);
        store.Record("a", "copilot");
        time.Advance(TimeSpan.FromSeconds(1));
        store.Record("b", "agy");
        time.Advance(TimeSpan.FromSeconds(1));
        store.Record("a", "cursor"); // a is now the most recent
        time.Advance(TimeSpan.FromSeconds(1));
        store.Record("c", "codex");

        Assert.Equal(2, store.Count);
        Assert.Null(store.Get("b"));
        var reopened = new AcpLastAgentStore(path);
        Assert.Equal(2, reopened.Count);
        Assert.Null(reopened.Get("b"));
        Assert.Equal("cursor", reopened.Get("a"));
        Assert.Equal("codex", reopened.Get("c"));
    }

    [Fact]
    public void OversizedOrEmptyInputIsIgnored()
    {
        var store = new AcpLastAgentStore(null);
        store.Record(new string('k', AcpLastAgentStore.MaxKeyChars + 1), "copilot");
        store.Record("p", new string('a', AcpLastAgentStore.MaxAgentIdChars + 1));
        store.Record("", "copilot");
        store.Record("p", " ");
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void AFileThatCannotBeOpened_IsLeftAlone_AndTheStoreRunsInMemory()
    {
        // A directory where the database should be: SQLite cannot open it.
        var path = Path.Combine(_root, "acp-agents.db");
        Directory.CreateDirectory(path);
        var store = new AcpLastAgentStore(path);
        Assert.False(store.IsPersistent);
        store.Record("p", "copilot");
        Assert.Equal("copilot", store.Get("p"));
        Assert.True(Directory.Exists(path));
    }
}

/// <summary>
/// The daemon's half of D10 over the wire: <c>acp.agents</c> answers from the variable, the registry and the store,
/// and a create that names no agent starts the project's last one. Mutates <c>BEAGLE_ACP_COMMAND</c>.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class AcpAgentPickerRpcTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagleterm-tests", "acp-picker-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly string? _priorEnv = Environment.GetEnvironmentVariable(AcpAgentChoice.EnvVar);
    private TranscriptStore _transcripts = null!;
    private AcpRpcHandler _handler = null!;
    private AcpLastAgentStore _store = null!;

    public Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable(AcpAgentChoice.EnvVar, null);
        _transcripts = new TranscriptStore(Path.Combine(_root, "transcripts"));
        _store = new AcpLastAgentStore(null);
        _handler = new AcpRpcHandler(_clients, _transcripts)
        {
            LastAgents = _store,
            // The project a directory is in: here, the directory itself.
            ProjectKeyOf = cwd => cwd is null ? null : "folder:" + cwd,
        };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable(AcpAgentChoice.EnvVar, _priorEnv);
        await _handler.DisposeAsync();
        foreach (var c in _clients.Values) await c.DisposeAsync();
        await _transcripts.DisposeAsync();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* see AcpLastAgentStoreTests.Dispose */ }
    }

    private ServerClient Client(out MemoryStream output)
    {
        output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        _clients[client.Id] = client;
        return client;
    }

    private static JsonRpcRequest Request(int id, string method, object args)
        => JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, args))!;

    private static JsonElement Reply(MemoryStream output, int id)
        => Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Single(m => m.TryGetProperty("id", out var v) && v.GetInt32() == id);

    private async Task<JsonElement> Agents(string cwd)
    {
        var client = Client(out var output);
        await _handler.HandleAsync("acp.agents", client, Request(1, "acp.agents", new { cwd }), CancellationToken.None);
        return Reply(output, 1).GetProperty("result");
    }

    [Fact]
    public async Task ThePickerPreselectsTheAgentThisProjectLastStarted()
    {
        var project = AppContext.BaseDirectory;
        _handler.RecordLastAgent(project, "cursor");

        var menu = await Agents(project);
        Assert.False(menu.GetProperty("useEnvCommand").GetBoolean());
        Assert.Equal("cursor", menu.GetProperty("lastAgentId").GetString());
        Assert.Equal("cursor", menu.GetProperty("preselect").GetString());
        var ids = menu.GetProperty("agents").EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToList();
        Assert.Equal(["copilot", "agy", "opencode", "codex", "cursor"], ids);

        // Another project on this host has its own (none yet): the default is preselected.
        var other = await Agents(Path.GetTempPath());
        Assert.False(other.TryGetProperty("lastAgentId", out var none) && none.ValueKind != JsonValueKind.Null);
        Assert.Equal(AcpService.DefaultAgentCommand, other.GetProperty("preselect").GetString());
    }

    [Fact]
    public async Task WithBeagleAcpCommandSet_TheHostSaysToStartIt_WithNoPicker()
    {
        _handler.RecordLastAgent(AppContext.BaseDirectory, "cursor");
        Environment.SetEnvironmentVariable(AcpAgentChoice.EnvVar, "node mock-acp.js");
        var menu = await Agents(AppContext.BaseDirectory);
        Assert.True(menu.GetProperty("useEnvCommand").GetBoolean());
    }

    [Fact]
    public void OnlyAnAgentTheRegistryKnowsIsRecorded()
    {
        _handler.RecordLastAgent("/p", "my-own-agent --serve");
        Assert.Null(_store.Get("folder:/p"));
        _handler.RecordLastAgent("/p", "/opt/bin/codex-acp");
        Assert.Equal("codex", _store.Get("folder:/p"));
    }

    [Fact]
    public async Task ACreateThatNamesNoAgent_StartsTheProjectsLastAgent_AndAFailedStartRecordsNothing()
    {
        var project = AppContext.BaseDirectory;
        _store.Record("folder:" + project, "codex");
        var journal = (AgentSessionJournal)typeof(AcpRpcHandler)
            .GetField("_journal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(_handler)!;
        string? reserved = null;
        // Read the command the create reserved, then stop it before any agent is launched: what this pins is the
        // choice, not whether the host has the agent installed.
        _handler.CreateReservedForTest = () =>
        {
            Assert.True(journal.TryGet("bare", out var entry));
            reserved = entry.Command;
            throw new InvalidOperationException("stopped by the test before launch");
        };
        var client = Client(out var output);

        await _handler.HandleAsync("acp.create", client,
            Request(1, "acp.create", new { sessionId = "bare", correlationId = "c1", cwd = project }), CancellationToken.None);

        Assert.Equal("codex", reserved);
        Assert.True(Reply(output, 1).TryGetProperty("error", out _));
        // A start that failed recorded nothing new (a different agent would have replaced it).
        Assert.Equal("codex", _store.Get("folder:" + project));

        // With the variable set, a bare create leaves the choice to it: nothing is substituted.
        Environment.SetEnvironmentVariable(AcpAgentChoice.EnvVar, "node mock-acp.js");
        var client2 = Client(out _);
        await _handler.HandleAsync("acp.create", client2,
            Request(2, "acp.create", new { sessionId = "bare", correlationId = "c2", cwd = project }), CancellationToken.None);
        Assert.Null(reserved);
    }

    [Fact]
    public void AcpAgentsIsAReadThatQueuesBehindNoConversation()
    {
        Assert.True(DispatchOrdering.HasPolicy("acp.agents"));
        Assert.Null(DispatchOrdering.KeyFor(Request(1, "acp.agents", new { cwd = "/p", sessionId = "s" }), authenticated: true));
        // The conversation's own requests still chain on it.
        Assert.NotNull(DispatchOrdering.KeyFor(Request(2, "acp.input", new { sessionId = "s" }), authenticated: true));
    }
}
