using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Integration;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>sm.getCompletions</c> with <c>bashMode</c>: a path word is answered by the daemon the bash way
/// (<c>BashModeCompletion</c>), never by the runspace's <c>TabExpansion2</c>; without <c>bashMode</c> the runspace answers
/// as before. The session's <c>TabExpansion2</c> is replaced by one that answers nothing, so which of the two answered is
/// visible in the reply.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BashModeCompletionRoutingTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _completes = new();
    private readonly string _dir = TestTemp.CreateSubdirectory("bash-route-").FullName;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
        _bridge.NotificationReceived += (_, e) =>
        {
            if (e.Method == "sm.complete" && e.Params is { } p && p.TryGetProperty("executionId", out var x) && x.GetString() is { } id)
                Done(id).TrySetResult();
        };
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private TaskCompletionSource Done(string id)
        => _completes.GetOrAdd(id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    private async Task<JsonElement> CompleteAsync(string smId, string input, bool bashMode)
    {
        var reply = await _bridge.SendRequestAsync("sm.getCompletions",
            new { sessionManagerId = smId, input, cursorPosition = input.Length, bashMode }).WaitAsync(TestTimeouts.Hang);
        Assert.False(reply.IsError, reply.Error?.Message);
        // No completions is a null result, which the wire leaves out.
        return reply.Result!.Value.TryGetProperty("result", out var result) ? result : default;
    }

    [Fact]
    public async Task ABashModePath_IsAnsweredTheBashWay_AndPowerShellMode_StillAsksTheRunspace()
    {
        var connect = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", sessionKey = "bash-mode-completion" }).WaitAsync(TestTimeouts.Hang);
        Assert.False(connect.IsError, connect.Error?.Message);
        var smId = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        var exec = await _bridge.SendRequestAsync("sm.exec", new
        {
            command = "function global:TabExpansion2 { param($inputScript, $cursorColumn) }",
            sessionId = smId,
            bashMode = false,
        }).WaitAsync(TestTimeouts.Hang);
        Assert.False(exec.IsError, exec.Error?.Message);
        await Done(exec.Result!.Value.GetProperty("executionId").GetString()!).Task.WaitAsync(TestTimeouts.Hang);

        var abs = _dir.Replace('\\', '/').TrimEnd('/');
        var input = $"ls {abs}/sr";

        var bash = await CompleteAsync(smId, input, bashMode: true);
        Assert.Equal(JsonValueKind.Object, bash.ValueKind);
        Assert.Equal(3, bash.GetProperty("replacementIndex").GetInt32());
        var item = Assert.Single(bash.GetProperty("completions").EnumerateArray());
        Assert.Equal($"{abs}/src/", item.GetProperty("completionText").GetString());
        Assert.Equal("providerContainer", item.GetProperty("resultType").GetString());

        // PowerShell mode: the runspace's (silenced) TabExpansion2 answers, so nothing beyond history.
        var ps = await CompleteAsync(smId, input, bashMode: false);
        Assert.True(ps.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                    || !ps.GetProperty("completions").EnumerateArray().Any(c => c.GetProperty("completionText").GetString() == $"{abs}/src/"));
    }
}
