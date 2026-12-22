using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Integration;
using Xunit;
using BeagleTerm.Tests.Helpers;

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

    [Fact]
    public void ParseNameVersion_SplitsALine_AndRejectsWhatIsNotOne()
    {
        Assert.Equal(("Pester", "5.7.1"), SmModuleScripts.ParseNameVersion(" Pester|5.7.1\r\n"));
        Assert.Null(SmModuleScripts.ParseNameVersion("Pester"));
        Assert.Null(SmModuleScripts.ParseNameVersion("|5.7.1"));
    }

    [Fact]
    public void Unload_WithAVersion_LeavesOtherLoadedVersionsAlone()
    {
        Assert.Contains("-eq '2.0.0'", SmModuleScripts.Unload("Pester", "2.0.0"));
        Assert.DoesNotContain("Where-Object", SmModuleScripts.Unload("Pester", null));
    }

    /// <summary>
    /// What the panel may delete by hand is exactly the directory it would have installed into.
    /// Everything else — another module's directory, the module root, a path that only starts
    /// the same, a link — is refused and left to Uninstall-Module.
    /// </summary>
    [Fact]
    public void UserModuleDirectory_AcceptsOnlyTheModulesOwnDirectoryUnderTheUserRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"beagle-usermods-{Guid.NewGuid():N}");
        try
        {
            var versioned = Directory.CreateDirectory(Path.Combine(root, "Pester", "5.7.1")).FullName;
            var flat = Directory.CreateDirectory(Path.Combine(root, "Flat")).FullName;
            Directory.CreateDirectory(Path.Combine(root, "Pester2", "5.7.1"));
            var elsewhere = Directory.CreateDirectory(Path.Combine(root + "-system", "Pester", "5.7.1")).FullName;

            Assert.Equal(versioned, SmModuleScripts.UserModuleDirectory(versioned, root, "Pester", "5.7.1"));
            Assert.Equal(flat, SmModuleScripts.UserModuleDirectory(flat, root, "Flat", "1.0"));

            Assert.Null(SmModuleScripts.UserModuleDirectory(elsewhere, root, "Pester", "5.7.1"));
            Assert.Null(SmModuleScripts.UserModuleDirectory(root, root, "Pester", "5.7.1"));
            Assert.Null(SmModuleScripts.UserModuleDirectory(
                Path.Combine(root, "Pester2", "5.7.1"), root, "Pester", "5.7.1"));
            Assert.Null(SmModuleScripts.UserModuleDirectory(
                Path.Combine(root, "Pester", "9.9.9"), root, "Pester", "9.9.9")); // not on disk
            Assert.Null(SmModuleScripts.UserModuleDirectory(versioned, root, "Pester", ".."));
        }
        finally
        {
            foreach (var dir in new[] { root, root + "-system" })
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RemoveModuleDirectory_RemovesOneVersion_AndTheModuleDirectoryOnlyWhenItWasTheLast()
    {
        var root = Path.Combine(Path.GetTempPath(), $"beagle-rmmod-{Guid.NewGuid():N}");
        try
        {
            var v1 = Directory.CreateDirectory(Path.Combine(root, "Pester", "1.0.0")).FullName;
            var v2 = Directory.CreateDirectory(Path.Combine(root, "Pester", "2.0.0")).FullName;
            File.WriteAllText(Path.Combine(v1, "Pester.psd1"), "@{}");
            File.WriteAllText(Path.Combine(v2, "Pester.psd1"), "@{}");

            SmModuleScripts.RemoveModuleDirectory(v1);
            Assert.False(Directory.Exists(v1));
            Assert.True(File.Exists(Path.Combine(v2, "Pester.psd1")));
            Assert.Equal([v2], Directory.GetFileSystemEntries(Path.Combine(root, "Pester")));

            SmModuleScripts.RemoveModuleDirectory(v2);
            Assert.False(Directory.Exists(Path.Combine(root, "Pester")));
            Assert.True(Directory.Exists(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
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
            await done.Task.WaitAsync(TestTimeouts.Hang);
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

    /// <summary>
    /// The dock keeps a failed job until the user has seen it, and a window that reloads learns from the list
    /// whether they had: seen is the job's own, told to every client.
    /// </summary>
    [Fact]
    public async Task Jobs_SeenIsKeptWithTheEndedJob_AndAnnounced()
    {
        var smId = await ConnectAsync("rt-jobs-seen");
        await ExecAndWaitAsync(smId, "Start-Job { Start-Sleep 60 } | Out-Null");
        async Task<JsonElement> JobWhen(Func<JsonElement, bool> ready)
        {
            for (var i = 0; i < 100; i++)
            {
                var list = await _bridge.SendRequestAsync("sm.jobs.list", new { sessionManagerId = smId });
                Assert.False(list.IsError, list.Error?.Message);
                var jobs = list.Result!.Value.GetProperty("jobs");
                if (jobs.GetArrayLength() > 0 && ready(jobs[0])) return jobs[0].Clone();
                await Task.Delay(100);
            }
            throw new Xunit.Sdk.XunitException("the job never got there");
        }
        var instanceId = (await JobWhen(_ => true)).GetProperty("instanceId").GetString()!;
        var announced = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.NotificationReceived += (_, e) =>
        {
            if (e.Method == "job.seen" && e.Params is { } p) announced.TrySetResult(p.GetProperty("instanceId").GetString()!);
        };

        // Nothing has ended yet: there is no end to have seen.
        var early = await _bridge.SendRequestAsync("sm.jobs.seen", new { sessionManagerId = smId, instanceId });
        Assert.False(early.IsError, early.Error?.Message);
        Assert.False(early.Result!.Value.GetProperty("success").GetBoolean());

        await _bridge.SendRequestAsync("sm.jobs.stop", new { sessionManagerId = smId, instanceId });
        Assert.False((await JobWhen(j => j.GetProperty("state").GetString() != "Running")).GetProperty("seen").GetBoolean());

        var seen = await _bridge.SendRequestAsync("sm.jobs.seen", new { sessionManagerId = smId, instanceId });
        Assert.True(seen.Result!.Value.GetProperty("success").GetBoolean());
        Assert.Equal(instanceId, await announced.Task.WaitAsync(TestTimeouts.Hang));
        Assert.True((await JobWhen(_ => true)).GetProperty("seen").GetBoolean());

        var missing = await _bridge.SendRequestAsync("sm.jobs.seen",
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

    /// <summary>
    /// The GUI's bash toggle warns from this. It used to read the GUI's own companion runspace,
    /// which no command ran on; the answer has to be the manager's own.
    /// </summary>
    [Fact]
    public async Task Status_ReportsTheManagersOwnPsBashState()
    {
        var smId = await ConnectAsync("rt-psbash");
        Assert.True(_server.Server.ManagerRegistryForTest.TryGet(smId, out var sm));

        var status = await _bridge.SendRequestAsync("sm.status", new { sessionManagerId = smId });
        Assert.False(status.IsError, status.Error?.Message);
        var v = status.Result!.Value;

        Assert.Equal(sm.Host.PsBashModuleLoaded, v.GetProperty("psBashLoaded").GetBoolean());
        // A null error is omitted on the wire (the daemon's writer drops nulls).
        var error = v.TryGetProperty("psBashError", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        Assert.Equal(sm.Host.PsBashLoadError, error);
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
