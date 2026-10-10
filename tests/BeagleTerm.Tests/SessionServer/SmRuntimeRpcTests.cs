using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Integration;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>Pure parts of the module scripts: quoting, validation, parse.</summary>
public class SmModuleScriptsTests
{
    [Theory]
    [InlineData("Pester", true)]
    [InlineData("Az.Accounts", true)]
    [InlineData("a'; Remove-Item /", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidName(string? name, bool expected) =>
        Assert.Equal(expected, SmModuleScripts.IsValidName(name));

    [Fact]
    public void Quote_DoublesEmbeddedQuotes() =>
        Assert.Equal("'it''s'", SmModuleScripts.Quote("it's"));

    [Fact]
    public void ParseModules_AcceptsSingleObjectAndEmpty()
    {
        Assert.Empty(SmModuleScripts.ParseModules("[]"));
        var one = SmModuleScripts.ParseModules("""{"Name":"M","Version":"1.2.3","ExportedCommands":"a,b"}""");
        var m = Assert.Single(one);
        Assert.Equal("M", m["name"]);
        Assert.Equal("1.2.3", m["version"]);
        Assert.Equal(new[] { "a", "b" }, (string[])m["exportedCommands"]!);
    }
}

/// <summary>
/// The session manager's jobs/variables/status are answered by the daemon that owns the runspace —
/// the one a command ran on — not by a GUI-side stand-in.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class SmRuntimeRpcTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;

    public async Task InitializeAsync() => (_server, _bridge) = await InProcessSessionServer.CreateAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task<string> ConnectAsync(string key)
    {
        var connect = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = key });
        Assert.False(connect.IsError, connect.Error?.Message);
        return connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;
    }

    private async Task ExecAndWaitAsync(string smId, string command)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void On(object? s, WorkspaceNotificationEventArgs e) { if (e.Method == "sm.complete") done.TrySetResult(); }
        _bridge.NotificationReceived += On;
        try
        {
            var exec = await _bridge.SendRequestAsync("sm.exec", new { command, sessionId = smId, bashMode = false });
            Assert.False(exec.IsError, exec.Error?.Message);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { _bridge.NotificationReceived -= On; }
    }

    /// <summary>
    /// <c>session.list</c> is what the GUI reconciles against after an SSH reconnect, and it reads
    /// <c>running</c> off every entry. A PowerShell manager's entry carried none, so each one that
    /// survived the reconnect was reported as exited.
    /// </summary>
    [Fact]
    public async Task SessionList_ReportsALiveSessionManagerAsRunning()
    {
        var smId = await ConnectAsync("rt-list");

        var list = await _bridge.SendRequestAsync("session.list");
        Assert.False(list.IsError, list.Error?.Message);
        var entry = list.Result!.Value.GetProperty("sessions").EnumerateArray()
            .Single(s => s.GetProperty("sessionId").GetString() == smId);

        Assert.Equal("ps", entry.GetProperty("type").GetString());
        Assert.True(entry.GetProperty("running").GetBoolean());
    }

    [Fact]
    public async Task Variable_SetByExec_IsReadBack_AndUnknownManagerIsAnError()
    {
        var smId = await ConnectAsync("rt-var");
        await ExecAndWaitAsync(smId, "$btProbe = 'from-exec'");

        var got = await _bridge.SendRequestAsync("sm.variable.get", new { sessionManagerId = smId, name = "btProbe" });
        Assert.False(got.IsError, got.Error?.Message);
        Assert.Equal("from-exec", got.Result!.Value.GetProperty("value").GetString());

        var bad = await _bridge.SendRequestAsync("sm.variable.get", new { sessionManagerId = "nope", name = "btProbe" });
        Assert.True(bad.IsError);
    }

    [Fact]
    public async Task Jobs_StartedOnTheManager_AreListedStoppedAndRemovedThere()
    {
        var smId = await ConnectAsync("rt-jobs");
        await ExecAndWaitAsync(smId, "Start-Job { Start-Sleep 60 } | Out-Null");

        JsonElement job = default;
        for (var i = 0; i < 50 && job.ValueKind == JsonValueKind.Undefined; i++)
        {
            var list = await _bridge.SendRequestAsync("sm.jobs.list", new { sessionManagerId = smId });
            Assert.False(list.IsError, list.Error?.Message);
            var jobs = list.Result!.Value.GetProperty("jobs");
            if (jobs.GetArrayLength() > 0) job = jobs[0].Clone();
            else await Task.Delay(100);
        }
        Assert.NotEqual(JsonValueKind.Undefined, job.ValueKind);
        var instanceId = job.GetProperty("instanceId").GetString()!;

        var stop = await _bridge.SendRequestAsync("sm.jobs.stop", new { sessionManagerId = smId, instanceId });
        Assert.True(stop.Result!.Value.GetProperty("success").GetBoolean());

        var remove = await _bridge.SendRequestAsync("sm.jobs.remove",
            new { sessionManagerId = smId, instanceId, force = true });
        Assert.True(remove.Result!.Value.GetProperty("success").GetBoolean());

        var after = await _bridge.SendRequestAsync("sm.jobs.list", new { sessionManagerId = smId });
        Assert.Equal(0, after.Result!.Value.GetProperty("jobs").GetArrayLength());

        var missing = await _bridge.SendRequestAsync("sm.jobs.stop",
            new { sessionManagerId = smId, instanceId = Guid.NewGuid().ToString() });
        Assert.True(missing.IsError);
    }

    [Fact]
    public async Task Status_ReportsRunning_WhileACommandHoldsTheRunspace()
    {
        var smId = await ConnectAsync("rt-status");
        var idle = await _bridge.SendRequestAsync("sm.status", new { sessionManagerId = smId });
        Assert.False(idle.Result!.Value.GetProperty("isRunning").GetBoolean());

        var exec = await _bridge.SendRequestAsync("sm.exec",
            new { command = "Start-Sleep -Seconds 3", sessionId = smId, bashMode = false });
        Assert.False(exec.IsError, exec.Error?.Message);
        await Task.Delay(500);

        var busy = await _bridge.SendRequestAsync("sm.status", new { sessionManagerId = smId });
        Assert.True(busy.Result!.Value.GetProperty("isRunning").GetBoolean());
    }

    [Fact]
    public async Task Modules_Import_RunsOnTheManagersRunspace_AndRejectsInjection()
    {
        var smId = await ConnectAsync("rt-mod");
        var ok = await _bridge.SendRequestAsync("sm.modules.import",
            new { sessionManagerId = smId, name = "Microsoft.PowerShell.Utility" });
        Assert.False(ok.IsError, ok.Error?.Message);
        Assert.True(ok.Result!.Value.GetProperty("success").GetBoolean());

        var bad = await _bridge.SendRequestAsync("sm.modules.import",
            new { sessionManagerId = smId, name = "x'; Remove-Item /" });
        Assert.True(bad.IsError);
    }
}
