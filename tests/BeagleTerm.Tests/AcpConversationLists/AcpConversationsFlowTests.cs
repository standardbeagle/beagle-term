using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.AcpConversationLists;

/// <summary><c>acp.conversations</c> end to end: a daemon of its own and <c>Fixtures/mock-acp.js --list-sessions</c>.</summary>
[Trait("Category", "Integration")]
public sealed class AcpConversationsFlowTests : IDisposable
{
    private static readonly TimeSpan Timeout = TestTimeouts.Hang;
    private readonly TestTempDir _dir = TestTempDir.Create("acp-conversations");
    private string ListFile => _dir.File("sessions.json");

    public void Dispose() => _dir.Dispose();

    private static string? MockCommand(string flags)
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ') || flags.Contains(' ') && TestTemp.Root.Contains(' ')) return null;
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"), Arguments = "--version",
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            });
            if (p is null || !p.WaitForExit(TestTimeouts.Hang) || p.ExitCode != 0) return null;
        }
        catch { return null; }
        return $"node {script} {flags}".TrimEnd();
    }

    private static async Task CreateAsync(DaemonWireClient wire, string id, string command, string? resume = null)
    {
        var created = await wire.RequestAsync("acp.create", new
        {
            sessionId = id, correlationId = "c-" + id, command, cwd = AppContext.BaseDirectory, resumeAgentSessionId = resume,
        });
        Assert.False(created.TryGetProperty("error", out _), created.GetRawText());
        await wire.WaitForNotificationAsync("acp.created", Timeout);
    }

    [SkippableFact]
    public async Task TheList_SaysWhatTheAgentKeeps_AndWhetherItsFolderIsThere()
    {
        var command = MockCommand($"--list-sessions {ListFile}");
        Skip.If(command is null, "Node or a space-free path unavailable");
        File.WriteAllText(ListFile, JsonSerializer.Serialize(new object[]
        {
            new object[]
            {
                new { sessionId = "old-1", title = "Fix the build", updatedAt = "2026-12-30T10:00:00Z", cwd = _dir.Path },
                new { sessionId = "old-2", title = "Moved away", updatedAt = "2026-12-29T10:00:00Z", cwd = _dir.File("gone") },
            },
            new object[] { new { sessionId = "old-3", title = "The oldest" } },
        }));
        await using var server = IsolatedDaemon.Create();
        await server.StartLocalAsync();
        await using var wire = await DaemonWireClient.ConnectSocketAsync(server.LocalSocketPath);
        await CreateAsync(wire, "list-1", command!);

        var first = (await wire.RequestAsync("acp.conversations", new { sessionId = "list-1" })).GetProperty("result");

        Assert.True(first.GetProperty("supported").GetBoolean());
        var items = first.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("old-1", items[0].GetProperty("id").GetString());
        Assert.Equal("Fix the build", items[0].GetProperty("title").GetString());
        Assert.Equal("2026-12-30T10:00:00Z", items[0].GetProperty("lastActivity").GetString());
        Assert.True(items[0].GetProperty("folderExists").GetBoolean());
        Assert.False(items[1].GetProperty("folderExists").GetBoolean());

        var second = (await wire.RequestAsync("acp.conversations",
            new { sessionId = "list-1", cursor = first.GetProperty("nextCursor").GetString() })).GetProperty("result");
        Assert.Equal("old-3", second.GetProperty("items")[0].GetProperty("id").GetString());
        // An agent that names no folder was asked about this chat's.
        Assert.Equal(AppContext.BaseDirectory, second.GetProperty("items")[0].GetProperty("cwd").GetString());
        Assert.False(second.TryGetProperty("nextCursor", out var more) && more.ValueKind != JsonValueKind.Null);
    }

    [SkippableFact]
    public async Task AnAgentWithoutAList_IsSaidToHaveNone()
    {
        var command = MockCommand("");
        Skip.If(command is null, "Node or a space-free path unavailable");
        await using var server = IsolatedDaemon.Create();
        await server.StartLocalAsync();
        await using var wire = await DaemonWireClient.ConnectSocketAsync(server.LocalSocketPath);
        await CreateAsync(wire, "list-2", command!);

        var answer = (await wire.RequestAsync("acp.conversations", new { sessionId = "list-2" })).GetProperty("result");

        Assert.False(answer.GetProperty("supported").GetBoolean());
        Assert.Equal(0, answer.GetProperty("items").GetArrayLength());
    }

    /// <summary>A sign-in that was good at the start and is not any more: the chat says so, and never goes on looking ready.</summary>
    [SkippableFact]
    public async Task ASignInLostSinceTheStart_MakesTheChatSignedOut()
    {
        var command = MockCommand($"--list-sessions {ListFile}");
        Skip.If(command is null, "Node or a space-free path unavailable");
        await using var server = IsolatedDaemon.Create();
        await server.StartLocalAsync();
        await using var wire = await DaemonWireClient.ConnectSocketAsync(server.LocalSocketPath);
        await CreateAsync(wire, "list-3", command!);

        var answer = await wire.RequestAsync("acp.conversations", new { sessionId = "list-3" });

        Assert.Contains("is signed out", answer.GetProperty("error").GetProperty("message").GetString());
        var said = (await wire.WaitForNotificationAsync("acp.signedOut", Timeout)).GetProperty("params");
        Assert.Equal("list-3", said.GetProperty("sessionId").GetString());
        Assert.Equal("auth-required", said.GetProperty("reason").GetString());
    }

    [SkippableFact]
    public async Task AConversationOpenInAnotherChat_NamesThatChat()
    {
        var command = MockCommand($"--list-sessions {ListFile}");
        Skip.If(command is null, "Node or a space-free path unavailable");
        await using var server = IsolatedDaemon.Create();
        await server.StartLocalAsync();
        await using var wire = await DaemonWireClient.ConnectSocketAsync(server.LocalSocketPath);
        await CreateAsync(wire, "open-1", command!);
        await CreateAsync(wire, "open-2", command!);
        var chats = (await wire.RequestAsync("acp.list", new { })).GetProperty("result").GetProperty("sessions");
        var other = chats.EnumerateArray().Single(c => c.GetProperty("sessionId").GetString() == "open-1")
            .GetProperty("agentSessionId").GetString();
        File.WriteAllText(ListFile, JsonSerializer.Serialize(new[] { new[] { new { sessionId = other, title = "Open there" } } }));

        var answer = (await wire.RequestAsync("acp.conversations", new { sessionId = "open-2" })).GetProperty("result");

        Assert.Equal("open-1", answer.GetProperty("items")[0].GetProperty("openIn").GetString());
    }

    /// <summary>A list can be old: what was chosen from it is not opened twice, and is again once the other chat is closed.</summary>
    [SkippableFact]
    public async Task AConversationChosenFromAList_IsNotOpenedByTwoChats()
    {
        var command = MockCommand("--load-session");
        Skip.If(command is null, "Node or a space-free path unavailable");
        await using var server = IsolatedDaemon.Create();
        await server.StartLocalAsync();
        await using var wire = await DaemonWireClient.ConnectSocketAsync(server.LocalSocketPath);
        await CreateAsync(wire, "two-1", command!);
        var chats = (await wire.RequestAsync("acp.list", new { })).GetProperty("result").GetProperty("sessions");
        var conversation = chats[0].GetProperty("agentSessionId").GetString();
        object Chosen(string id) => new
        {
            sessionId = id, correlationId = "c-" + id, command, cwd = AppContext.BaseDirectory, resumeAgentSessionId = conversation, notIfOpen = true,
        };

        var refused = await wire.RequestAsync("acp.create", Chosen("two-2"));
        Assert.Contains("open in another chat", refused.GetProperty("error").GetProperty("message").GetString());

        Assert.False((await wire.RequestAsync("acp.close", new { sessionId = "two-1" })).TryGetProperty("error", out _));
        var opened = await wire.RequestAsync("acp.create", Chosen("two-2"));
        Assert.False(opened.TryGetProperty("error", out _), opened.GetRawText());
    }

    [Fact]
    public async Task AnUnknownChat_IsRefused()
    {
        await using var server = IsolatedDaemon.Create();
        await server.StartLocalAsync();
        await using var wire = await DaemonWireClient.ConnectSocketAsync(server.LocalSocketPath);

        Assert.True((await wire.RequestAsync("acp.conversations", new { sessionId = "nobody" })).TryGetProperty("error", out _));
        Assert.True((await wire.RequestAsync("acp.conversations", new { })).TryGetProperty("error", out _));
    }
}
