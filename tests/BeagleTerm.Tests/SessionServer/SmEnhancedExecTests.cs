using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Enhanced commands (docs/features/enhanced-commands.md) over a real session: a typed <c>git status</c> opens the
/// view, keeps what was typed in the transcript, and stays git's own wherever the user or the line says so.
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class SmEnhancedExecTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ServerClient _client;
    private readonly SmRpcHandler _handler;
    private readonly LockedStream _output = new();
    private readonly string _root = TestTemp.CreateSubdirectory("bt-enhanced-").FullName;
    private string Repo => Path.Combine(_root, "my repo");
    private string Plain => Path.Combine(_root, "plain");
    private string _session = "";
    private long _nextId;

    public SmEnhancedExecTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _handler = new SmRpcHandler(new SessionManagerRegistry(_managers, new(), new()));
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Repo);
        Directory.CreateDirectory(Plain);
        await GitAsync("init", "-q");
        await File.WriteAllTextAsync(Path.Combine(Repo, "new file.txt"), "hello\n");
        _session = (await Call("sm.connect", new { connectionKind = "local", sessionKey = "enhanced" })).GetProperty("sessionManagerId").GetString()!;
        await Run(new { sessionId = _session, command = $"Set-Location -LiteralPath '{Repo}'", bashMode = false });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GitStatus_OpensTheView_AndTheTranscriptKeepsWhatWasTyped(bool bashMode)
    {
        var (reply, frames) = await Run(Typed("git status", bashMode));

        Assert.Equal("ps", reply.GetProperty("route").GetString());
        Assert.Equal("Git status view", reply.GetProperty("enhanced").GetProperty("title").GetString());
        Assert.False(reply.GetProperty("enhanced").TryGetProperty("unavailable", out _));
        Assert.Contains(frames, f => Method(f) is "sm.object" or "sm.objects" && f.GetRawText().Contains("new file.txt"));
        var command = await LastCommand();
        Assert.Equal("git status", command.GetProperty("data").GetString());
        Assert.Equal("Git status view", command.GetProperty("enhanced").GetString());
    }

    /// <summary>Scripts, agents and bctl send no key: what they run is never replaced.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("other")]
    [InlineData("something-else")]
    public async Task WithoutTheEnterKey_TheStandardCommandRuns(string? key)
    {
        var (reply, _) = await Run(new { sessionId = _session, command = "git status", bashMode = true, enhance = key is null ? null : new { key } });

        Assert.False(reply.TryGetProperty("enhanced", out _), reply.GetRawText());
    }

    [Theory]
    [InlineData("git status --porcelain")]
    [InlineData("git status | cat")]
    [InlineData("git status; git log")]
    public async Task ALineTheViewCannotHonour_RunsAsTyped(string command)
    {
        var (reply, _) = await Run(Typed(command, true));

        Assert.False(reply.TryGetProperty("enhanced", out _), reply.GetRawText());
    }

    [Fact]
    public async Task StandardAsTheDefault_SwapsTheKeys()
    {
        const string rules = """{"version":1,"enter":"standard"}""";
        var (enter, _) = await Run(new { sessionId = _session, command = "git status", bashMode = true, enhance = new { key = "enter", rules } });
        var (other, _) = await Run(new { sessionId = _session, command = "git status", bashMode = true, enhance = new { key = "other", rules } });

        Assert.False(enter.TryGetProperty("enhanced", out _), enter.GetRawText());
        Assert.Equal("git-status", other.GetProperty("enhanced").GetProperty("ruleId").GetString());
    }

    [Fact]
    public async Task RunAgain_OpensTheViewWhateverTheKeysDo()
    {
        var (reply, _) = await Run(new
        {
            sessionId = _session, command = "git status", bashMode = true,
            enhance = new { key = "enhanced", rules = """{"version":1,"enter":"standard"}""" },
        });

        Assert.Equal("git-status", reply.GetProperty("enhanced").GetProperty("ruleId").GetString());
    }

    [Fact]
    public async Task OutsideARepository_TheStandardCommandRuns_AndTheBlockSaysWhy()
    {
        await Run(new { sessionId = _session, command = $"Set-Location -LiteralPath '{Plain}'", bashMode = false });

        var (_, frames) = await Run(Typed("git status", true));

        Assert.Contains(frames, f => f.GetRawText().Contains("Git status view could not open: this folder is not in a git repository. The standard command ran."));
        Assert.False((await LastCommand()).TryGetProperty("enhanced", out var kept) && kept.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task DashC_OpensTheViewOfThatFolder()
    {
        await Run(new { sessionId = _session, command = $"Set-Location -LiteralPath '{Plain}'", bashMode = false });

        var (_, frames) = await Run(Typed("git -C '../my repo' status", true));

        Assert.Contains(frames, f => Method(f) is "sm.object" or "sm.objects" && f.GetRawText().Contains("new file.txt"));
    }

    [Fact]
    public async Task ABashAlias_IsReadAsWhatItStandsFor()
    {
        await Run(new { sessionId = _session, command = "alias gs='git status'", bashMode = true });

        var preview = await Preview("gs", true);

        Assert.Equal("git-status", preview.GetProperty("ruleId").GetString());
    }

    [Fact]
    public async Task ARuleThatRunsACommand_RunsItWithTheArguments()
    {
        const string rules = """{"version":1,"rules":[{"id":"my-1","match":"hello *","run":"Write-Output {args}"}]}""";

        var (reply, frames) = await Run(new { sessionId = _session, command = "hello 'big world'", bashMode = false, enhance = new { key = "enter", rules } });

        Assert.False(reply.GetProperty("enhanced").GetProperty("view").GetBoolean());
        Assert.Contains(frames, f => f.GetRawText().Contains("big world") && Method(f) != "");
    }

    [Fact]
    public async Task Preview_SaysWhatEachKeyDoes_AndWhyTheViewCannotOpen()
    {
        var here = await Preview("git status", true);
        Assert.Equal(("enhanced", "standard"), (here.GetProperty("enter").GetString(), here.GetProperty("other").GetString()));
        Assert.False(here.TryGetProperty("unavailable", out _));

        await Run(new { sessionId = _session, command = $"Set-Location -LiteralPath '{Plain}'", bashMode = false });
        Assert.Equal("this folder is not in a git repository", (await Preview("git status", true)).GetProperty("unavailable").GetString());

        var none = await Call(SmRpcHandler.EnhancePreviewMethod, new { sessionId = _session, command = "git push", bashMode = true });
        Assert.False(none.TryGetProperty("match", out _));
    }

    [Fact]
    public async Task Rules_NamesTheBrokenOnes_AndKeepsTheRest()
    {
        var reply = await Call(SmRpcHandler.EnhanceRulesMethod, new
        {
            rules = """{"version":1,"choices":{"git-log":"off"},"rules":[{"id":"bad","match":"","run":"x"},{"id":"ok","match":"git diff ...","standard":true}]}""",
        });

        Assert.True(reply.GetProperty("readable").GetBoolean());
        Assert.Equal("bad", Assert.Single(reply.GetProperty("problems").EnumerateArray()).GetProperty("rule").GetString());
        var rules = reply.GetProperty("rules").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetString()!);
        Assert.Equal("off", rules["git-log"].GetProperty("choice").GetString());
        Assert.True(rules["ok"].GetProperty("standard").GetBoolean());
    }

    /// <summary>The line is typed while a checkout still runs: what counts is the branch it finds, not the one before.</summary>
    [SkippableTheory]
    [InlineData("main", "feature", true)]
    [InlineData("feature", "main", false)]
    public async Task ARebaseTypedWhileACheckoutRuns_IsAboutTheBranchAfterIt(string before, string after, bool opens)
    {
        Skip.IfNot(BeagleTerm.PowerShell.Git.GitHistoryApplyService.WorksOnThisHost, "Apply is not switched on here yet");
        await GitAsync("config", "user.name", "Test");
        await GitAsync("config", "user.email", "test@example.com");
        await GitAsync("checkout", "-q", "-b", "main");
        await GitAsync("commit", "-q", "--allow-empty", "-m", "Base");
        await GitAsync("checkout", "-q", "-b", "feature");
        await File.WriteAllTextAsync(Path.Combine(Repo, "mine.txt"), "1\n");
        await GitAsync("add", "mine.txt");
        await GitAsync("commit", "-q", "-m", "Mine");
        await GitAsync("checkout", "-q", "main");
        await GitAsync("commit", "-q", "--allow-empty", "-m", "Theirs");
        await GitAsync("checkout", "-q", before);
        var tip = File.ReadAllText(Path.Combine(Repo, ".git", "refs", "heads", "feature"));
        var gate = Path.Combine(_root, "go");

        var checkout = await Call(SmRpcHandler.ExecRoutedMethod, new
        {
            sessionId = _session, bashMode = false,
            command = $"while (-not (Test-Path -LiteralPath '{gate}')) {{ Start-Sleep -Milliseconds 20 }}; git checkout -q {after}",
        });
        var rebase = await Call(SmRpcHandler.ExecRoutedMethod, Typed("git rebase main", false));
        await File.WriteAllTextAsync(gate, "");
        await Finish(checkout);
        var (_, frames) = await Finish(rebase);

        var said = string.Join('\n', frames.Select(f => f.GetRawText()));
        Assert.Equal(opens, said.Contains("BeagleGitHistory"));
        Assert.Equal(!opens, said.Contains("Nothing ran."));
        Assert.Equal(tip, File.ReadAllText(Path.Combine(Repo, ".git", "refs", "heads", "feature")));
    }

    private object Typed(string command, bool bashMode) => new { sessionId = _session, command, bashMode, enhance = new { key = "enter" } };

    private async Task<JsonElement> Preview(string command, bool bashMode) =>
        (await Call(SmRpcHandler.EnhancePreviewMethod, new { sessionId = _session, command, bashMode })).GetProperty("match");

    private async Task<JsonElement> LastCommand() =>
        (await Call("sm.getHistory", new { sessionId = _session })).GetProperty("entries").EnumerateArray()
            .Last(e => e.GetProperty("kind").GetString() == "command");

    /// <summary>One command to its end: the reply, and every notification about it.</summary>
    private async Task<(JsonElement Reply, JsonElement[] Frames)> Run(object payload)
    {
        return await Finish(await Call(SmRpcHandler.ExecRoutedMethod, payload));
    }

    private async Task<(JsonElement Reply, JsonElement[] Frames)> Finish(JsonElement reply)
    {
        if (reply.GetProperty("route").GetString() != "ps") return (reply, []);
        var id = reply.GetProperty("executionId").GetString();
        JsonElement[] Mine() => _output.Lines().Where(f => Method(f) != "" && f.GetRawText().Contains(id!)).ToArray();
        var waited = Stopwatch.StartNew();
        while (!Mine().Any(f => Method(f) == "sm.complete"))
        {
            if (waited.Elapsed > Bound) throw new TimeoutException($"The command never finished: {reply.GetRawText()}");
            await Task.Delay(20);
        }
        return (reply, Mine());
    }

    private async Task<JsonElement> Call(string method, object payload)
    {
        var id = ++_nextId;
        await _handler.HandleAsync(method, _client, new JsonRpcRequest(id, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None)
            .WaitAsync(Bound);
        var reply = _output.Lines().Single(l => Method(l) == "" && l.GetProperty("id").GetInt64() == id);
        Assert.True(reply.TryGetProperty("result", out var result), reply.GetRawText());
        return result;
    }

    private static string Method(JsonElement frame) => frame.TryGetProperty("method", out var m) ? m.GetString()! : "";

    private async Task GitAsync(params string[] args)
    {
        using var git = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("git"), args) { WorkingDirectory = Repo, CreateNoWindow = true })!;
        await git.WaitForExitAsync().WaitAsync(Bound);
        Assert.Equal(0, git.ExitCode);
    }

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        await _client.DisposeAsync();
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        TestTemp.TryDelete(_root); // Windows: a program the test ran can hold its folder a moment longer
    }

    /// <summary>The wire, readable while an execution still writes to it.</summary>
    private sealed class LockedStream : MemoryStream
    {
        private readonly Lock _gate = new();
        public override void Write(byte[] buffer, int offset, int count) { lock (_gate) base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { lock (_gate) base.Write(buffer); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Write(buffer, offset, count); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { Write(buffer.Span); return default; }

        public JsonElement[] Lines()
        {
            string text;
            lock (_gate) text = Encoding.UTF8.GetString(GetBuffer(), 0, (int)Length);
            // A frame still being written has no end of line yet.
            return text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();
        }
    }
}
