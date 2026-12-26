using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PsRemote;
using BeagleTerm.SessionServer.RemoteTerminals;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Sessions;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// <c>process.spawn {remote}</c> on a session server and a holder over their real pipes; the other computer is a stand-in. Whatever
/// is refused has started nothing, there or here.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RemoteTerminalStartTests : IAsyncLifetime
{
    private const string Uri = "psremote://user@host.example?transport=wsman";

    private readonly TestRemoteHolder _holder = new(PsRemoteTransportConfig.ParseUri(Uri));
    private readonly FakeRemoteHost _host = new();
    private Daemon _server = null!;
    private DaemonWireClient _client = null!;
    private string _managerId = "";

    public async Task InitializeAsync()
    {
        _server = Daemon.CreateIsolatedForTests();
        await _server.StartAsync();
        var dialer = _host.Dialer with { Holder = OpenHolderAsync };
        var handler = _server.HandlerForTests<SmRpcHandler>();
        handler.OpenRemote = (config, credential, name, id, ct) => PsRemoteChannel.OpenAsync(config, credential, name, id, dialer, ct);
        handler.RemoteDialer = dialer;
        _client = await DaemonWireClient.ConnectAsync(_server);
        _managerId = LiveUpgradeTests.Result(await _client.RequestAsync("sm.connect",
            new { connectionKind = "psremote", connectionUri = Uri, sessionKey = "remote-start" }), "sm.connect").GetProperty("sessionManagerId").GetString()!;
    }

    private async Task<(BeagleTerm.SessionServer.PtyHost.PtyHostClient, RemoteTargetInfo)> OpenHolderAsync(
        PsRemoteTransportConfig config, System.Management.Automation.PSCredential? credential, bool mayCompile, CancellationToken ct)
    {
        var holder = await _holder.ServerAsync();
        try { return (holder, await RemoteHolderLauncher.OpenConnectionAsync(holder, config, TestRemoteHolder.Credential(), mayCompile, ct)); }
        catch
        {
            await holder.DisposeAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _server.DisposeAsync();
        await _holder.DisposeAsync();
    }

    private static Task Until(Func<bool> what) => EventWaiters.WaitForConditionAsync(what, TestTimeouts.Hang);

    private async Task<(string? Reason, string? Refusal, string? Message)> RefusedAsync(object parameters)
    {
        var error = (await _client.RequestAsync("process.spawn", parameters)).GetProperty("error");
        var data = error.GetProperty("data");
        return (data.GetProperty("reason").GetString(), data.GetProperty("refusal").GetString(), error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task ATerminal_StartsOnTheOtherComputer_AndItsHolderEndsWithIt()
    {
        var started = LiveUpgradeTests.Result(await _client.RequestAsync("process.spawn", new
        {
            sessionManagerId = _managerId, command = "cmd.exe", args = new[] { "/k", "echo a b" }, cwd = @"C:\work", cols = 80, rows = 24,
            remote = new { mayCompile = true },
        }), "process.spawn");
        var id = started.GetProperty("processId").GetString()!;
        Assert.Equal("host.example", started.GetProperty("remote").GetProperty("host").GetString());
        Assert.Equal("cmd.exe /k \"echo a b\"", _holder.Target.Only.CommandLine);
        Assert.Equal([true], _holder.Agreed);

        _holder.Target.Write("hello");
        await LiveUpgradeTests.WaitForOutputAsync(_client, id, s => s.Contains("hello", StringComparison.Ordinal), "hello");
        LiveUpgradeTests.Result(await _client.RequestAsync("process.input",
            new { processId = id, data = Convert.ToBase64String(Encoding.UTF8.GetBytes("k")) }), "process.input");
        await Until(() => _holder.Target.Only.Typed.ToString() == "k");
        var managed = _server.ProcessHandlerForTests.LiveProcesses().Single(p => p.Id == id);
        Assert.Null(managed.Model.Pid); // the number over there is another program's here

        LiveUpgradeTests.Result(await _client.RequestAsync("process.kill", new { processId = id }), "process.kill");
        await _holder.Running.WaitAsync(TestTimeouts.Hang);
    }

    /// <summary>The window hears of a silence, of what is missing, and at the end why the terminal was lost.</summary>
    [Fact]
    public async Task HowTheLinkIs_IsSaidToTheWindow_AndWhyItWasLost()
    {
        var started = LiveUpgradeTests.Result(await _client.RequestAsync("process.spawn",
            new { sessionManagerId = _managerId, command = "cmd.exe", cols = 80, rows = 24, remote = new { mayCompile = true } }), "process.spawn");
        var id = started.GetProperty("processId").GetString()!;
        var managed = _server.ProcessHandlerForTests.LiveProcesses().Single(p => p.Id == id);
        await Until(() => managed.RemoteLink?["link"]?.GetValue<string>() == "up");
        async Task<string?> ListedAsync() => LiveUpgradeTests.Result(await _client.RequestAsync("process.listActivity", new { }), "process.listActivity")
            .GetProperty("processes").EnumerateArray().Single(p => p.GetProperty("processId").GetString() == id)
            .GetProperty("remote").GetProperty("host").GetString();
        Assert.Equal("host.example", await ListedAsync());

        _holder.Target.Found = false;
        _holder.Target.Broken = true;
        LiveUpgradeTests.Result(await _client.RequestAsync("process.input",
            new { processId = id, data = Convert.ToBase64String(Encoding.UTF8.GetBytes("k")) }), "process.input");
        await Until(() => managed.RemoteLink?["link"]?.GetValue<string>() == "lost");
        Assert.False(string.IsNullOrEmpty(managed.RemoteLink!["reason"]!.GetValue<string>()));
    }

    /// <summary>What the command bar asks: only a program that needs a terminal is given one, and nothing ran before.</summary>
    [Fact]
    public async Task ATypedLine_IsRoutedToATerminal_OnlyWhenItsProgramNeedsOne()
    {
        var vim = LiveUpgradeTests.Result(await _client.RequestAsync("sm.execRouted", new { sessionId = _managerId, command = @"vim C:\work\a.txt" }), "sm.execRouted");
        Assert.Equal("pty", vim.GetProperty("route").GetString());
        Assert.Equal(["vim", @"C:\work\a.txt"], vim.GetProperty("argv").EnumerateArray().Select(a => a.GetString()));
        var date = LiveUpgradeTests.Result(await _client.RequestAsync("sm.execRouted", new { sessionId = _managerId, command = "hostname" }), "sm.execRouted");
        Assert.Equal("ps", date.GetProperty("route").GetString());
        Assert.Empty(_holder.Dialled);
    }

    /// <summary>This computer's home and variables are not put into a line for the other one.</summary>
    [Fact]
    public async Task AnExplicitTerminalsLine_IsNotExpandedHere()
    {
        var launch = LiveUpgradeTests.Result(await _client.RequestAsync("ps.resolveLaunch", new { sessionId = _managerId, command = "more ~/a.txt" }), "ps.resolveLaunch");
        Assert.True(!launch.TryGetProperty("argv", out var argv) || argv.ValueKind == JsonValueKind.Null, launch.GetRawText());
    }

    [Fact]
    public async Task WithoutACommand_TheShellOfTheEndpointIsStarted()
    {
        var started = LiveUpgradeTests.Result(await _client.RequestAsync("process.spawn",
            new { sessionManagerId = _managerId, remote = new { mayCompile = false } }), "process.spawn");
        Assert.Equal("powershell.exe", started.GetProperty("command").GetString()); // the stand-in runs 5.1
        Assert.Equal("powershell.exe", _holder.Target.Only.CommandLine);
    }

    /// <summary>A caller that does not know of terminals over there gets the refusal it always got.</summary>
    [Fact]
    public async Task OnlyACallerThatAsksForOne_GetsOne()
    {
        var reply = await _client.RequestAsync("process.spawn", new { sessionManagerId = _managerId, command = "cmd.exe" });
        Assert.True(reply.TryGetProperty("error", out _), reply.GetRawText());
        Assert.Empty(_holder.Dialled);
        Assert.Empty(_server.ProcessHandlerForTests.LiveProcesses());
    }

    [Fact]
    public async Task ARefusalOfTheOtherComputer_IsToldInItsWords_AndTheHolderIsLeft()
    {
        _holder.Target.RefuseOpen = new RemoteTerminalRefusedException(RemoteTerminalRefusedException.CompileNotAgreed, "May it compile?");
        var ask = new { sessionManagerId = _managerId, command = "cmd.exe", remote = new { mayCompile = false } };
        Assert.Equal(("remote-terminal-refused", RemoteTerminalRefusedException.CompileNotAgreed, "May it compile?"), await RefusedAsync(ask));
        Assert.Equal(0, _holder.Target.Starts);
        Assert.Empty(_server.ProcessHandlerForTests.LiveProcesses());
        await _holder.Running.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task AProgramThatCanNotStart_IsToldWithTheReason_AndTheHolderIsLeft()
    {
        _holder.Target.RefuseStart = new RemoteTerminalRefusedException("StartFailed", "host.example could not start the program: not found");
        Assert.Equal(("remote-terminal-refused", "StartFailed", "host.example could not start the program: not found"),
            await RefusedAsync(new { sessionManagerId = _managerId, command = "nope.exe", remote = new { mayCompile = false } }));
        Assert.Empty(_server.ProcessHandlerForTests.LiveProcesses());
        await _holder.Running.WaitAsync(TestTimeouts.Hang);
    }

    [Theory]
    [InlineData("env", """{"BEAGLE_X":"1"}""")]
    [InlineData("secrets", """["A_KEY"]""")]
    [InlineData("template", "\"claude\"")]
    [InlineData("launch", "\"operation\"")]
    [InlineData("endWithParent", "true")]
    [InlineData("usePty", "false")]
    public async Task WhatBelongsToThisComputer_IsRefused_NotLeftOut(string name, string value)
    {
        var ask = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            $$"""{"sessionManagerId":"{{_managerId}}","command":"cmd.exe","remote":{"mayCompile":true},"{{name}}":{{value}}}""")!;
        var (reason, refusal, message) = await RefusedAsync(ask);
        Assert.Equal(("remote-terminal-refused", "OnlyHere"), (reason, refusal));
        Assert.Contains($"'{name}'", message);
        Assert.Empty(_holder.Dialled);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("\"host.example\"")]
    public async Task AWishForTheOtherComputerSaidWrongly_StartsNothingHere(string remote)
    {
        var here = LiveUpgradeTests.Result(await _client.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "here" }), "sm.connect").GetProperty("sessionManagerId").GetString();
        var ask = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>($$"""{"sessionManagerId":"{{here}}","command":"cmd.exe","remote":{{remote}}}""")!;
        Assert.Equal("BadRequest", (await RefusedAsync(ask)).Refusal);
        Assert.Empty(_server.ProcessHandlerForTests.LiveProcesses());
    }

    [Fact]
    public async Task ASessionOfThisComputer_StartsNoneOverThere()
    {
        var here = LiveUpgradeTests.Result(await _client.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "here" }), "sm.connect").GetProperty("sessionManagerId").GetString();
        Assert.Equal("NotRemote", (await RefusedAsync(new { sessionManagerId = here, command = "cmd.exe", remote = new { mayCompile = true } })).Refusal);
        Assert.Empty(_server.ProcessHandlerForTests.LiveProcesses());
    }

    // ── what is signed in with ──

    private static System.Management.Automation.PSCredential Password(string word)
    {
        var password = new System.Security.SecureString();
        foreach (var c in word) password.AppendChar(c);
        return new System.Management.Automation.PSCredential("user", password);
    }

    [Fact]
    public void AMistypedPassword_DoesNotTakeThePlaceOfOneThatWorks()
    {
        var works = Password("works");
        var signIn = new RemoteSignIn(works);
        var mistyped = Password("mistyped");
        Assert.True(signIn.Give(mistyped));
        Assert.Same(works, signIn.Current);

        // Refused after a change over there: the one kept aside is tried, once.
        Assert.True(signIn.Refused(works));
        Assert.Same(mistyped, signIn.Current);
        Assert.False(signIn.Refused(mistyped));

        // Nothing works now: the next one is used at once.
        var next = Password("next");
        Assert.True(signIn.Give(next));
        Assert.Same(next, signIn.Current);
        Assert.False(signIn.Refused(next));
    }

    [Fact]
    public void ATabWithTheOldPassword_DoesNotDropTheNewOne()
    {
        var old = Password("old");
        var signIn = new RemoteSignIn(old);
        var changed = Password("changed");
        signIn.Give(changed);
        Assert.False(signIn.Give(Password("old")));
        Assert.True(signIn.Refused(old));
        Assert.Same(changed, signIn.Current);
    }
}
