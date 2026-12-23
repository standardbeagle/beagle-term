using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Integration;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A real spare, adopted through <c>sm.connect</c>: the second connect takes the ready host
/// instead of building one, and the manager it gets is indistinguishable from a built one —
/// requested cwd applied, host named after the manager's id, commands and jobs working.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class SpareHostAdoptionTests
{
    private static async Task<JsonElement> ConnectAsync(ISessionBridge bridge, string key, string? cwd = null)
    {
        var r = await bridge.SendRequestAsync("sm.connect",
                new { connectionKind = "local", sessionKey = key, requestedCwd = cwd })
            .WaitAsync(TestTimeouts.Hang);
        Assert.False(r.IsError, r.Error?.Message);
        return r.Result!.Value;
    }

    private static async Task WaitForSpare(SpareHostPool<SpareHost> pool)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!pool.Snapshot().Ready && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.True(pool.Snapshot().Ready, "the spare was never built");
    }

    [Fact]
    public async Task TheNextConnect_AdoptsTheSpare_AndBehavesLikeABuiltManager()
    {
        var (server, bridge) = await InProcessSessionServer.CreateAsync();
        await using var _ = server;
        var builtIds = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var pool = new SpareHostPool<SpareHost>(spec =>
        {
            var spare = SpareHost.Build(spec);
            builtIds.Add(spare.SessionId);
            return spare;
        });
        server.Server.EnableSpareHosts(pool);

        await ConnectAsync(bridge, "spare-seed");
        await WaitForSpare(pool);

        // The run's own temp root, not a TestTempDir: it lives for the whole run, so the process directory
        // PowerShell moves along with the runspace is never a folder deleted under a later test.
        var cwd = TestTemp.Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var adopted = await ConnectAsync(bridge, "spare-adopter", cwd);

        // The manager IS the spare: it took the id the spare was built under.
        var smId = adopted.GetProperty("sessionManagerId").GetString()!;
        Assert.Contains(smId, builtIds);
        Assert.Equal(Path.GetFullPath(cwd).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(adopted.GetProperty("cwd").GetString()!).TrimEnd(Path.DirectorySeparatorChar));

        // The host carries the manager's own id, as a built one does.
        var list = await bridge.SendRequestAsync("session.list").WaitAsync(TestTimeouts.Hang);
        var entry = list.Result!.Value.GetProperty("sessions").EnumerateArray()
            .Single(s => s.GetProperty("sessionId").GetString() == smId);
        Assert.Equal($"remote-{smId[..8]}", entry.GetProperty("name").GetString());

        // A command runs in the requested directory on the adopted runspace.
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new System.Text.StringBuilder();
        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            if (e.Method is "sm.output" or "sm.object") lock (output) output.Append(p.GetRawText());
            if (e.Method == "sm.complete") lock (output) done.TrySetResult(output.ToString());
        }
        bridge.NotificationReceived += OnNotification;
        try
        {
            var exec = await bridge.SendRequestAsync("sm.exec",
                    new { command = "(Get-Location).Path", sessionId = smId, bashMode = false })
                .WaitAsync(TestTimeouts.Hang);
            Assert.False(exec.IsError, exec.Error?.Message);
            var text = await done.Task.WaitAsync(TestTimeouts.Hang);
            Assert.Contains(Path.GetFileName(cwd), text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            bridge.NotificationReceived -= OnNotification;
        }
    }

    /// <summary>
    /// B10 on the spare path: the runspace's Env: drive was bound at BUILD time, to the store the
    /// spare made for itself, so the adopting manager must read and write that same store — a
    /// fresh one would be a panel nothing in the runspace reads.
    /// </summary>
    [Fact]
    public async Task AnAdoptedSpare_SharesOneSessionEnvironmentBetweenPanelAndRunspace()
    {
        var (server, bridge) = await InProcessSessionServer.CreateAsync();
        await using var _ = server;
        var built = new System.Collections.Concurrent.ConcurrentDictionary<string, SpareHost>();
        using var pool = new SpareHostPool<SpareHost>(spec =>
        {
            var spare = SpareHost.Build(spec);
            built[spare.SessionId] = spare;
            return spare;
        });
        server.Server.EnableSpareHosts(pool);

        var seedId = (await ConnectAsync(bridge, "spare-env-seed")).GetProperty("sessionManagerId").GetString()!;
        await WaitForSpare(pool);
        var smId = (await ConnectAsync(bridge, "spare-env-adopter")).GetProperty("sessionManagerId").GetString()!;
        Assert.True(built.TryGetValue(smId, out var spare), "the second connect did not adopt the spare");

        var managers = server.Server.ManagerRegistryForTest.Managers;
        var sm = managers[smId];
        Assert.Same(spare.Environment, sm.Env);

        Task RunAsync(SessionManagerInstance target, string command)
            => target.ExecuteAsync(command, _ => { }, _ => { }, _ => { }).WaitAsync(TestTimeouts.Hang);

        // Panel → runspace.
        Assert.True(sm.SetEnvironmentVariable("BEAGLE_SPARE_ENV_PANEL", "from-panel"));
        await RunAsync(sm, "$global:spareEnvProbe = $env:BEAGLE_SPARE_ENV_PANEL");
        Assert.Equal("from-panel", sm.GetVariableValue("spareEnvProbe")?.ToString());

        // Runspace → panel, and never into the seed session or the daemon process.
        await RunAsync(sm, "$env:BEAGLE_SPARE_ENV_SHELL = 'from-shell'");
        Assert.Equal("from-shell", sm.GetEnvironmentVariables()["BEAGLE_SPARE_ENV_SHELL"]);
        Assert.False(managers[seedId].GetEnvironmentVariables().ContainsKey("BEAGLE_SPARE_ENV_SHELL"));
        Assert.Null(Environment.GetEnvironmentVariable("BEAGLE_SPARE_ENV_SHELL"));
    }

    [Fact]
    public async Task ADifferentDefaultRc_DoesNotAdoptTheSpare()
    {
        var (server, bridge) = await InProcessSessionServer.CreateAsync();
        await using var _ = server;
        using var pool = new SpareHostPool<SpareHost>(SpareHost.Build);
        server.Server.EnableSpareHosts(pool);

        await ConnectAsync(bridge, "spare-seed-rc");
        await WaitForSpare(pool);

        var r = await bridge.SendRequestAsync("sm.connect",
                new { connectionKind = "local", sessionKey = "spare-other-rc", defaultPsBashRc = "alias zz='echo zz'" })
            .WaitAsync(TestTimeouts.Hang);
        Assert.False(r.IsError, r.Error?.Message);

        // The mismatched spare was discarded and a new one is built for the new spec.
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!pool.Snapshot().Ready && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.True(pool.Snapshot().Ready);
    }
}
