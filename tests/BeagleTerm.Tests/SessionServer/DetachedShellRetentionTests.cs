using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Reflection;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.Settings;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A detached shell a user owns is kept until it is shut down (production-readiness B02). The
/// sweep used to dispose a desktop pane's runspace ten minutes after the GUI went away unless a
/// command was running, so an idle shell lost its variables, functions, directory and environment
/// while the pane came back looking like the same session.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class DetachedShellRetentionTests
{
    private static async Task<(ISessionBridge bridge, CancellationTokenSource cts, Task handler)>
        ConnectAsync(BeagleTerm.SessionServer.SessionServer server)
    {
        var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
        var s2cRead = new AnonymousPipeClientStream(PipeDirection.In, s2c.ClientSafePipeHandle);
        var c2s = new AnonymousPipeServerStream(PipeDirection.In);
        var c2sWrite = new AnonymousPipeClientStream(PipeDirection.Out, c2s.ClientSafePipeHandle);

        var serverClient = new ServerClient(new StreamReader(c2s), new StreamWriter(s2c) { AutoFlush = true });
        var bridge = new SessionBridge(
            new StreamReader(s2cRead), new StreamWriter(c2sWrite) { AutoFlush = true }, "retention-test");
        bridge.StartReading();

        var cts = new CancellationTokenSource();
        var handler = server.HandleStreamClientAsync(serverClient, cts.Token);

        var auth = string.IsNullOrEmpty(server.AuthKey)
            ? await bridge.SendRequestAsync("health", new { })
            : await bridge.SendRequestAsync("auth", new { key = server.AuthKey });
        Assert.False(auth.IsError, $"auth failed: {auth.Error?.Message}");
        return (bridge, cts, handler);
    }

    // A nonzero seed: private registry and transcript store, never the user's.
    private static BeagleTerm.SessionServer.SessionServer NewServer() => new(port: 1);

    private static async Task DropAsync(ISessionBridge bridge, CancellationTokenSource cts, Task handler)
    {
        bridge.Dispose();
        await cts.CancelAsync();
        try { await handler.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* the client is gone either way */ }
    }

    private static Task RunAsync(SessionManagerInstance sm, string command)
        => sm.ExecuteAsync(command, _ => { }, _ => { }, _ => { }).WaitAsync(TestTimeouts.Hang);

    [Fact]
    public async Task AnAgedIdleUserShellSurvivesTheSweepWithItsVariablesFunctionsCwdAndEnv()
    {
        var server = NewServer();
        using var temp = TestTempDir.Create("b02");
        var dir = temp.Path;
        try
        {
            const string sessionKey = "desktop-pane-b02-kept";
            var (bridge, cts, handler) = await ConnectAsync(server);
            var connect = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey });
            Assert.False(connect.IsError, connect.Error?.Message);
            var smId = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;

            var managers = server.ManagerRegistryForTest.Managers;
            var sm = managers[smId];
            Assert.True(sm.UserOwned, "a connect with a sessionKey is a desktop pane's shell");

            await RunAsync(sm,
                "$global:b02Var = 'var-kept'; " +
                "function global:Get-B02Fn { 'fn-kept' }; " +
                "$env:BEAGLE_B02_SHELL_ENV = 'env-kept'; " +
                $"Set-Location -LiteralPath '{dir.Replace("'", "''")}'");

            await DropAsync(bridge, cts, handler);
            Assert.NotNull(sm.DisconnectedAt);
            Assert.False(sm.HasLiveWork, "the shell must be idle — this is the case the sweep used to take");

            // Detached for a month: far past the 10-minute abandonment TTL.
            SetDisconnectedAt(sm, DateTime.UtcNow - TimeSpan.FromDays(30));
            server.SweepAbandonedSessionManagers();

            Assert.True(managers.TryGetValue(smId, out var kept) && ReferenceEquals(kept, sm),
                "the production sweep disposed an idle detached user shell");

            var (bridge2, cts2, handler2) = await ConnectAsync(server);
            var again = await bridge2.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey });
            Assert.False(again.IsError, again.Error?.Message);
            var result = again.Result!.Value;
            Assert.True(result.GetProperty("reattached").GetBoolean());
            Assert.Equal(smId, result.GetProperty("sessionManagerId").GetString());
            Assert.Equal(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(result.GetProperty("cwd").GetString()!).TrimEnd(Path.DirectorySeparatorChar));

            // The same runspace: read every kind of shell state back through it.
            await RunAsync(sm, "$global:b02Probe = \"$b02Var|$(Get-B02Fn)|$env:BEAGLE_B02_SHELL_ENV|$((Get-Location).Path)\"");
            var probe = sm.GetVariableValue("b02Probe")?.ToString();
            Assert.Equal($"var-kept|fn-kept|env-kept|{(string)result.GetProperty("cwd").GetString()!}", probe);

            await RunAsync(sm, "Remove-Item Env:BEAGLE_B02_SHELL_ENV -ErrorAction SilentlyContinue");
            await DropAsync(bridge2, cts2, handler2);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AShellAdoptedThroughSmAttachIsKeptAsAUserShellAfterTheAdopterGoesAway()
    {
        var server = NewServer();
        try
        {
            const string sessionKey = "desktop-pane-b02-adopted";
            var (bridge, cts, handler) = await ConnectAsync(server);
            var connect = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey });
            Assert.False(connect.IsError, connect.Error?.Message);
            var smId = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;
            var managers = server.ManagerRegistryForTest.Managers;
            var sm = managers[smId];
            await RunAsync(sm, "$global:b02Adopted = 'adopted-kept'");
            await DropAsync(bridge, cts, handler);

            // Another, older window resumes the shell from its attach dialog (B07), then goes away too.
            var (adopter, adopterCts, adopterHandler) = await ConnectAsync(server);
            var attach = await adopter.SendRequestAsync("sm.attach", new { sessionManagerId = smId });
            Assert.False(attach.IsError, attach.Error?.Message);
            var adoptedKey = attach.Result!.Value.GetProperty("sessionKey").GetString()!;
            Assert.Equal(sessionKey, adoptedKey);
            Assert.True(sm.UserOwned, "a shell adopted through sm.attach is a user's shell");
            await DropAsync(adopter, adopterCts, adopterHandler);
            Assert.NotNull(sm.DisconnectedAt);

            SetDisconnectedAt(sm, DateTime.UtcNow - TimeSpan.FromDays(30));
            server.SweepAbandonedSessionManagers();
            Assert.True(managers.TryGetValue(smId, out var kept) && ReferenceEquals(kept, sm),
                "the sweep disposed a detached shell another window had adopted");

            // The adopter's reload connects under the key sm.attach handed it: the same shell.
            var (bridge3, cts3, handler3) = await ConnectAsync(server);
            var again = await bridge3.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = adoptedKey });
            Assert.False(again.IsError, again.Error?.Message);
            Assert.True(again.Result!.Value.GetProperty("reattached").GetBoolean());
            Assert.Equal(smId, again.Result!.Value.GetProperty("sessionManagerId").GetString());
            Assert.Equal("adopted-kept", sm.GetVariableValue("b02Adopted")?.ToString());
            await DropAsync(bridge3, cts3, handler3);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AKeylessManagerIsStillSweptOnceAgedAndIdle()
    {
        var server = NewServer();
        try
        {
            var (bridge, cts, handler) = await ConnectAsync(server);
            var connect = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.False(connect.IsError, connect.Error?.Message);
            var smId = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;
            var managers = server.ManagerRegistryForTest.Managers;
            Assert.False(managers[smId].UserOwned);

            await DropAsync(bridge, cts, handler);
            SetDisconnectedAt(managers[smId], DateTime.UtcNow - TimeSpan.FromMinutes(30));
            server.SweepAbandonedSessionManagers();

            Assert.False(managers.ContainsKey(smId), "a keyless manager nobody will come back for must still be swept");
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AConfiguredRetentionExpiresTheShellAndTheNextConnectIsToldItWasLost()
    {
        var server = NewServer();
        try
        {
            const string sessionKey = "desktop-pane-b02-expired";
            var retention = GetField<SmRpcHandler>(server, "_smHandler").ShellRetention;
            retention.Limit = TimeSpan.FromHours(1);

            var (bridge, cts, handler) = await ConnectAsync(server);
            var connect = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey });
            Assert.False(connect.IsError, connect.Error?.Message);
            var smId = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;
            var managers = server.ManagerRegistryForTest.Managers;
            await DropAsync(bridge, cts, handler);

            // Inside the limit (but past the keyless TTL): kept.
            SetDisconnectedAt(managers[smId], DateTime.UtcNow - TimeSpan.FromMinutes(30));
            server.SweepAbandonedSessionManagers();
            Assert.True(managers.ContainsKey(smId), "a user shell inside its configured retention was swept");

            // Past it: expired, and recorded.
            SetDisconnectedAt(managers[smId], DateTime.UtcNow - TimeSpan.FromHours(2));
            server.SweepAbandonedSessionManagers();
            Assert.False(managers.ContainsKey(smId));

            var (bridge2, cts2, handler2) = await ConnectAsync(server);
            var again = await bridge2.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey });
            Assert.False(again.IsError, again.Error?.Message);
            var result = again.Result!.Value;
            Assert.False(result.GetProperty("reattached").GetBoolean());
            var expired = result.GetProperty("shellExpired");
            Assert.Equal(JsonValueKind.Object, expired.ValueKind);
            Assert.Equal(1.0, expired.GetProperty("retentionHours").GetDouble());

            var fresh = managers[result.GetProperty("sessionManagerId").GetString()!];
            Assert.Contains(fresh.Console.GetHistory(),
                e => e.Kind == HistoryEntryKind.System && JsonSerializer.Serialize(e.Data).Contains("shell-expired"));

            // Reported once: the connect after that one is an ordinary reattach.
            Assert.Null(retention.TakeExpired(SessionManagerRegistry.IndexKeyFor(sessionKey, null)));
            await DropAsync(bridge2, cts2, handler2);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    private static T GetField<T>(object target, string name)
    {
        var f = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"field {name} not found");
        return (T)f.GetValue(target)!;
    }

    private static void SetDisconnectedAt(SessionManagerInstance sm, DateTime value)
        => typeof(SessionManagerInstance).GetProperty("DisconnectedAt")!.SetValue(sm, value);
}

/// <summary>The retention setting's parse: anything unclear keeps the shell, never shortens it.</summary>
public class DetachedShellRetentionParseTests
{
    private static TimeSpan? Parse(string? raw) =>
        ServerSettings.FromVariables(n => n == DetachedShellRetention.EnvVar ? raw : null).DetachedShellRetention;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("off")]
    [InlineData("OFF")]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("soon")]
    [InlineData("NaN")]
    public void NoLimit(string? raw) => Assert.Null(Parse(raw));

    [Theory]
    [InlineData("24", 24.0)]
    [InlineData("0.5", 0.5)]
    [InlineData(" 168 ", 168.0)]
    public void HoursLimit(string raw, double hours)
        => Assert.Equal(TimeSpan.FromHours(hours), Parse(raw));

    [Fact]
    public void WithoutALimitNothingExpires()
        => Assert.False(new DetachedShellRetention(null).HasExpired(DateTime.MinValue, DateTime.UtcNow));

    [Fact]
    public void ExpiryRecordsAreBounded()
    {
        var r = new DetachedShellRetention(TimeSpan.FromHours(1));
        var t = DateTime.UtcNow;
        for (var i = 0; i < DetachedShellRetention.MaxRecords + 10; i++)
            r.RecordExpired("key:" + i, t, t.AddSeconds(i));
        Assert.Null(r.TakeExpired("key:0"));
        Assert.NotNull(r.TakeExpired("key:" + (DetachedShellRetention.MaxRecords + 9)));
    }
}
