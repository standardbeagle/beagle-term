using Xunit;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.AiSession;

public class AiSessionManagerTests
{
    private static string MockAiPath =>
        Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures",
            OperatingSystem.IsWindows() ? "mock-ai.cmd" : "mock-ai.sh"));

    // --- Create ---

    [Fact]
    public void Create_ReturnsPositivePid()
    {
        using var manager = new AiSessionManager();
        var pid = manager.Create("sess-1", MockAiPath, Array.Empty<string>(), null);
        Assert.True(pid > 0);
    }

    [Fact]
    public void Create_DuplicateId_ThrowsArgumentException()
    {
        using var manager = new AiSessionManager();
        manager.Create("dup", MockAiPath, Array.Empty<string>(), null);

        Assert.Throws<ArgumentException>(() =>
            manager.Create("dup", MockAiPath, Array.Empty<string>(), null));
    }

    [Fact]
    public void Create_EmptySessionId_ThrowsArgumentException()
    {
        using var manager = new AiSessionManager();
        Assert.Throws<ArgumentException>(() =>
            manager.Create("", MockAiPath, Array.Empty<string>(), null));
    }

    [Fact]
    public void Create_EmptyCommand_ThrowsArgumentException()
    {
        using var manager = new AiSessionManager();
        Assert.Throws<ArgumentException>(() =>
            manager.Create("sess", "", Array.Empty<string>(), null));
    }

    [Fact]
    public void Create_IncrementsCount()
    {
        using var manager = new AiSessionManager();
        Assert.Equal(0, manager.Count);

        manager.Create("a", MockAiPath, Array.Empty<string>(), null);
        Assert.Equal(1, manager.Count);

        manager.Create("b", MockAiPath, Array.Empty<string>(), null);
        Assert.Equal(2, manager.Count);
    }

    [Fact]
    public void HasSession_ReturnsTrueForExistingSession()
    {
        using var manager = new AiSessionManager();
        manager.Create("exists", MockAiPath, Array.Empty<string>(), null);

        Assert.True(manager.HasSession("exists"));
        Assert.False(manager.HasSession("nonexistent"));
    }

    // --- Input ---

    [Fact]
    public void Input_NonexistentSession_ThrowsKeyNotFoundException()
    {
        using var manager = new AiSessionManager();
        Assert.Throws<KeyNotFoundException>(() =>
            manager.Input("no-such-session", "hello"));
    }

    [Fact]
    public void Input_SendsTextWithoutError()
    {
        using var manager = new AiSessionManager();
        manager.Create("input-test", MockAiPath, Array.Empty<string>(), null);

        // Should not throw
        manager.Input("input-test", "hello\n");
    }

    // --- Close ---

    [Fact]
    public void Close_ExistingSession_ReturnsTrueAndRemoves()
    {
        using var manager = new AiSessionManager();
        manager.Create("to-close", MockAiPath, Array.Empty<string>(), null);
        Assert.True(manager.HasSession("to-close"));

        var closed = manager.Close("to-close");
        Assert.True(closed);
        Assert.False(manager.HasSession("to-close"));
        Assert.Equal(0, manager.Count);
    }

    [Fact]
    public void Close_NonexistentSession_ReturnsFalse()
    {
        using var manager = new AiSessionManager();
        Assert.False(manager.Close("nope"));
    }

    // --- Output Notifications ---

    [Fact]
    public async Task OutputReceived_FiresOnProcessOutput()
    {
        using var manager = new AiSessionManager();
        var outputs = new List<(string sessionId, string data)>();
        manager.OutputReceived += (sid, data) => outputs.Add((sid, data));

        manager.Create("output-test", MockAiPath, Array.Empty<string>(), null);
        manager.Input("output-test", "hello world\n");

        // Wait for the mock to echo back
        for (int i = 0; i < 50 && outputs.Count == 0; i++)
            await Task.Delay(100);

        Assert.NotEmpty(outputs);
        Assert.Equal("output-test", outputs[0].sessionId);
        Assert.Contains("hello world", outputs[0].data);
    }

    // --- Exit Notifications ---

    [Fact]
    public async Task SessionExited_FiresOnProcessExit()
    {
        using var manager = new AiSessionManager();
        var exits = new List<(string sessionId, int exitCode)>();
        manager.SessionExited += (sid, code) => exits.Add((sid, code));

        manager.Create("exit-test", MockAiPath, Array.Empty<string>(), null);
        manager.Input("exit-test", "exit\n");

        for (int i = 0; i < 50 && exits.Count == 0; i++)
            await Task.Delay(100);

        Assert.Single(exits);
        Assert.Equal("exit-test", exits[0].sessionId);
        Assert.Equal(0, exits[0].exitCode);
    }

    [Fact]
    public async Task SessionExited_RemovesSessionFromManager()
    {
        using var manager = new AiSessionManager();
        var exited = new TaskCompletionSource();
        manager.SessionExited += (_, _) => exited.TrySetResult();

        manager.Create("auto-remove", MockAiPath, Array.Empty<string>(), null);
        manager.Input("auto-remove", "exit\n");

        await exited.Task.WaitAsync(TestTimeouts.Hang);
        Assert.False(manager.HasSession("auto-remove"));
    }

    // --- Dispose ---

    [Fact]
    public void Dispose_ClearsAllSessions()
    {
        var manager = new AiSessionManager();
        manager.Create("d1", MockAiPath, Array.Empty<string>(), null);
        manager.Create("d2", MockAiPath, Array.Empty<string>(), null);

        manager.Dispose();
        Assert.Equal(0, manager.Count);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var manager = new AiSessionManager();
        manager.Create("idem", MockAiPath, Array.Empty<string>(), null);
        manager.Dispose();
        manager.Dispose(); // Second dispose should not throw
    }
}
