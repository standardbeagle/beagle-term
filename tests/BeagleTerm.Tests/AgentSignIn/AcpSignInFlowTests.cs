using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.AgentSignIn;

/// <summary>
/// D9 end to end against <c>Fixtures/mock-acp.js --auth-required</c>: a signed-out agent is a chat in a
/// signed-out STATE — created, alive, journaled — that says what to run, not a failed create. Integration
/// (it spawns node), so it runs under <c>tman test</c> / a focused filter, not the fast gate.
/// </summary>
[Trait("Category", "Integration")]
public class AcpSignInFlowTests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Hang;

    private static string? MockCommand(string flags)
    {
        var script = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return null;
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"), Arguments = "--version",
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            });
            if (p is null) return null;
            p.WaitForExit(TestTimeouts.Hang);
            if (!p.HasExited || p.ExitCode != 0) return null;
        }
        catch { return null; }
        return $"node {script} {flags}".TrimEnd();
    }

    private static JsonElement Params(JsonElement notification) => notification.GetProperty("params");

    [SkippableFact]
    public async Task ASignedOutAgent_IsCreated_SaysWhatToRun_AndRefusesPrompts()
    {
        var command = MockCommand("--auth-required");
        Skip.If(command is null, "Node or a space-free mock-acp.js path unavailable");
        await using var server = IsolatedDaemon.Create();
        await server.StartLocalAsync();
        await using var wire = await DaemonWireClient.ConnectSocketAsync(server.LocalSocketPath);

        var created = await wire.RequestAsync("acp.create", new
        {
            sessionId = "signed-out-1", correlationId = "c-1", command, cwd = AppContext.BaseDirectory,
            initialPrompt = "hello",
        });
        Assert.False(created.TryGetProperty("error", out _), created.GetRawText());

        await wire.WaitForNotificationAsync("acp.created", Timeout);
        var signedOut = Params(await wire.WaitForNotificationAsync("acp.signedOut", Timeout));
        Assert.Equal("signed-out-1", signedOut.GetProperty("sessionId").GetString());
        Assert.Equal("auth-required", signedOut.GetProperty("reason").GetString());
        Assert.Equal("node", signedOut.GetProperty("agentName").GetString());
        // The daemon's wire omits nulls: an unregistered agent has no login command to show.
        Assert.False(signedOut.TryGetProperty("loginCommand", out var login) && login.ValueKind != JsonValueKind.Null);
        var method = signedOut.GetProperty("methods")[0];
        Assert.Equal("mock-login", method.GetProperty("id").GetString());
        Assert.Equal("Run `mock-acp login` in the terminal", method.GetProperty("description").GetString());

        // The order the chat relies on: it binds on created, then hears it is signed out.
        var order = wire.Notifications().Select(n => n.GetProperty("method").GetString()).ToList();
        Assert.True(order.IndexOf("acp.created") < order.IndexOf("acp.signedOut"), string.Join(", ", order));

        // A prompt is refused with the card's own text, not "not found" — and the initial prompt was never sent.
        var input = await wire.RequestAsync("acp.input", new { sessionId = "signed-out-1", content = "hi" });
        var error = input.GetProperty("error").GetProperty("message").GetString();
        Assert.Contains("is signed out", error);
        Assert.DoesNotContain(wire.Notifications(), n => n.GetProperty("method").GetString() == "acp.delta");
    }

    [SkippableFact]
    public async Task AReattach_ReplaysTheSignedOutState()
    {
        var command = MockCommand("--auth-required");
        Skip.If(command is null, "Node or a space-free mock-acp.js path unavailable");
        await using var server = IsolatedDaemon.Create();
        await server.StartLocalAsync();

        await using (var first = await DaemonWireClient.ConnectSocketAsync(server.LocalSocketPath))
        {
            var created = await first.RequestAsync("acp.create", new
            {
                sessionId = "signed-out-2", correlationId = "c-2", command, cwd = AppContext.BaseDirectory,
            });
            Assert.False(created.TryGetProperty("error", out _), created.GetRawText());
            await first.WaitForNotificationAsync("acp.signedOut", Timeout);
        }

        // The first window went away (a reload). The next one attaches and is shown the card again.
        await using var second = await DaemonWireClient.ConnectSocketAsync(server.LocalSocketPath);
        JsonElement attach = default;
        var deadline = DateTime.UtcNow + Timeout;
        do
        {
            // The disconnect is noticed asynchronously; until then the first client still holds it.
            attach = await second.RequestAsync("acp.attach", new { sessionId = "signed-out-2", correlationId = "c-2b" });
            if (!attach.TryGetProperty("error", out _)) break;
            await Task.Delay(100);
        } while (DateTime.UtcNow < deadline);
        Assert.False(attach.TryGetProperty("error", out _), attach.GetRawText());

        var replayed = Params(await second.WaitForNotificationAsync("acp.signedOut", Timeout));
        Assert.Equal("auth-required", replayed.GetProperty("reason").GetString());
        var attached = Params(await second.WaitForNotificationAsync("acp.attached", Timeout));
        // Alive and signed out — not exited: the agent process is kept for the user to retry beside.
        Assert.False(attached.TryGetProperty("exited", out var exited) && exited.GetBoolean());
    }

    [SkippableFact]
    public async Task AuthMethodsThenARefusedSessionNew_IsSessionRefused()
    {
        var command = MockCommand("--auth-required --auth-error-code -32603");
        Skip.If(command is null, "Node or a space-free mock-acp.js path unavailable");
        await using var server = IsolatedDaemon.Create();
        await server.StartLocalAsync();
        await using var wire = await DaemonWireClient.ConnectSocketAsync(server.LocalSocketPath);

        var created = await wire.RequestAsync("acp.create", new
        {
            sessionId = "refused-1", correlationId = "c-3", command, cwd = AppContext.BaseDirectory,
        });
        Assert.False(created.TryGetProperty("error", out _), created.GetRawText());
        var signedOut = Params(await wire.WaitForNotificationAsync("acp.signedOut", Timeout));
        Assert.Equal("session-refused", signedOut.GetProperty("reason").GetString());
    }

    [SkippableFact]
    public async Task AgyWithoutAModel_IsSignedOut_AndNotReady()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in for agy is a shell script");
        var mock = MockCommand("--no-models");
        Skip.If(mock is null, "Node or a space-free mock-acp.js path unavailable");
        using var dir = TestTempDir.Create("signin");
        var agy = dir.File("agy");
        await File.WriteAllTextAsync(agy, $"#!/bin/sh\nexec {mock}\n");
        File.SetUnixFileMode(agy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var acp = new AcpService();

        await acp.CreateSessionAsync(null, AppContext.BaseDirectory, agy, "no-models", ct: CancellationToken.None).WaitAsync(Timeout);

        var signIn = acp.SignInOf("no-models");
        Assert.Equal(AcpSignInReasons.NoModels, signIn?.Reason);
        Assert.Equal("agy", signIn?.LoginCommand);
        Assert.Null(signIn?.Conversation);
    }

    [SkippableFact]
    public async Task OnceSignedIn_ARetryStartsANormalSession()
    {
        using var dir = TestTempDir.Create("signin");
        var marker = dir.File("signed-in");
        var command = MockCommand($"--auth-required --signed-in-file {marker}");
        Skip.If(command is null || marker.Contains(' '), "Node or a space-free mock-acp.js path unavailable");
        await using var acp = new AcpService();
        await acp.CreateSessionAsync(null, AppContext.BaseDirectory, command, "before", ct: CancellationToken.None)
            .WaitAsync(Timeout);
        Assert.Equal(AcpSignInReasons.AuthRequired, acp.SignInOf("before")!.Reason);

        // The user ran the login (the mock's switch); Retry re-creates the session.
        await File.WriteAllTextAsync(marker, "signed in");
        await acp.CreateSessionAsync(null, AppContext.BaseDirectory, command, "after", ct: CancellationToken.None)
            .WaitAsync(Timeout);
        Assert.Null(acp.SignInOf("after"));
        Assert.NotNull(acp.AgentSessionIdOf("after"));
    }

    [SkippableFact]
    public async Task ARefusedAuthenticate_IsTyped_AsSignedOut()
    {
        using var dir = TestTempDir.Create("signin");
        var marker = dir.File("signed-in");
        var command = MockCommand($"--auth-required --signed-in-file {marker}");
        Skip.If(command is null || marker.Contains(' '), "Node or a space-free mock-acp.js path unavailable");
        await using var acp = new AcpService();
        AcpSignInRequired? raised = null;
        acp.SignInRequired += (_, s) => raised = s;
        await acp.CreateSessionAsync(null, AppContext.BaseDirectory, command, "auth", ct: CancellationToken.None)
            .WaitAsync(Timeout);
        Assert.Equal(AcpSignInReasons.AuthRequired, raised?.Reason);

        var ex = await Assert.ThrowsAsync<AcpSignedOutException>(
            () => acp.AuthenticateAsync("auth", "mock-login").WaitAsync(Timeout));
        Assert.Equal(AcpSignInReasons.AuthenticateFailed, ex.SignIn.Reason);
        Assert.Equal(AcpSignInReasons.AuthenticateFailed, raised?.Reason);
        Assert.Contains("mock-acp login", ex.Message);
    }
}
