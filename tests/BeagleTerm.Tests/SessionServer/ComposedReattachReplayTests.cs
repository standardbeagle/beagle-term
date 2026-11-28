using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Composed detach → NEW-bridge-reattach → output-replay coverage (epic: harden session
/// detach/reattach output buffering).
///
/// Existing tests cover the pieces in isolation: SmReattachTests proves an SM survives a full
/// client disconnect and reattaches (identity + cwd); ProcessSpawnTests.ProcessAttach_Reattaches
/// AfterDetach proves output delivery on the SAME bridge. This exercises the COMPOSED scenario the
/// review called out as untested: a client FULLY disconnects (drops the bridge), a brand-new bridge
/// reconnects and reattaches the SM, and the process's output reaches the NEW client's
/// process.output notification channel — the two paths use different channels, so the join is what
/// this test pins.
///
/// <para>
/// What arrives is now the PAINTED SCREEN from the server-side emulator, not a replay of the
/// buffered bytes (see ManagedProcess.ResumeDeliveryAsync). The assertion is unchanged and still
/// correct — the marker is on screen, so painting delivers it — but do not read a pass here as
/// evidence that transcript replay works; that path is only the fallback now.
/// </para>
///
/// [SkippableFact] + a unix-shell guard: process.spawn needs a real bash (Windows bash.exe is the
/// WSL launcher, not equivalent), so this visibly skips on Windows rather than silently no-opping
/// (project rule). Run on Linux/WSL to execute. Assertions poll (no fixed sleeps) to avoid the
/// known replay-test flake shape.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class ComposedReattachReplayTests
{
    private static readonly bool HasUnixShell =
        File.Exists("/bin/bash") || File.Exists("/usr/bin/bash");

    private static void SkipIfNoUnixShell() =>
        Skip.IfNot(HasUnixShell,
            "Requires a real unix shell (bash). Windows bash.exe is the WSL launcher and is not " +
            "equivalent. Run on Linux or in WSL to exercise this composed reattach/replay test.");

    /// <summary>Wires a fresh stream client to an existing in-process server and authenticates —
    /// each call is a distinct connection, so disposing one and opening another models a full
    /// client disconnect + brand-new bridge (not a same-bridge detach).</summary>
    private static async Task<(ISessionBridge bridge, CancellationTokenSource cts, Task handler)>
        ConnectAsync(BeagleTerm.SessionServer.SessionServer server)
    {
        var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
        var s2cRead = new AnonymousPipeClientStream(PipeDirection.In, s2c.ClientSafePipeHandle);
        var c2s = new AnonymousPipeServerStream(PipeDirection.In);
        var c2sWrite = new AnonymousPipeClientStream(PipeDirection.Out, c2s.ClientSafePipeHandle);

        var serverClient = new BeagleTerm.SessionServer.ServerClient(
            new StreamReader(c2s), new StreamWriter(s2c) { AutoFlush = true });
        var bridge = new SessionBridge(
            new StreamReader(s2cRead), new StreamWriter(c2sWrite) { AutoFlush = true }, "composed-test");
        bridge.StartReading();

        var cts = new CancellationTokenSource();
        var handler = server.HandleStreamClientAsync(serverClient, cts.Token);

        var auth = await bridge.SendRequestAsync("auth", new { key = server.AuthKey });
        Assert.False(auth.IsError, $"auth failed: {auth.Error?.Message}");
        return (bridge, cts, handler);
    }

    private static async Task DisconnectAsync(
        (ISessionBridge bridge, CancellationTokenSource cts, Task handler) conn)
    {
        conn.bridge.Dispose();
        await conn.cts.CancelAsync();
        try { await conn.handler.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
    }

    private static async Task PollAsync(Func<bool> cond, string what, int timeoutMs = 10_000)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"timed out waiting for: {what}");
            await Task.Delay(20);
        }
    }

    private static string Base64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    [SkippableFact]
    public async Task Disconnect_NewBridgeReattach_ReplaysBufferedProcessOutput()
    {
        SkipIfNoUnixShell();

        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            // --- Client 1: connect, create SM, spawn a process, detach it, buffer output ---
            var c1 = await ConnectAsync(server);
            var sm = await c1.bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.False(sm.IsError, $"sm.connect failed: {sm.Error?.Message}");
            var smId = sm.Result!.Value.GetProperty("sessionManagerId").GetString()!;

            var spawn = await c1.bridge.SendRequestAsync("process.spawn",
                new { sessionManagerId = smId, command = "bash", cols = 80, rows = 24 });
            Assert.False(spawn.IsError, $"process.spawn failed: {spawn.Error?.Message}");
            var processId = spawn.Result!.Value.GetProperty("processId").GetString()!;

            // Give bash a moment to be ready, then detach so subsequent output buffers server-side.
            await Task.Delay(300);
            var detach = await c1.bridge.SendRequestAsync("process.detach", new { processId });
            Assert.False(detach.IsError, $"process.detach failed: {detach.Error?.Message}");

            // Produce a distinctive marker WHILE detached — this output is buffered on the server.
            const string marker = "COMPOSED-REPLAY-MARKER-4f19c";
            var input = await c1.bridge.SendRequestAsync("process.input",
                new { processId, data = Base64($"echo {marker}\n") });
            Assert.False(input.IsError, $"process.input failed: {input.Error?.Message}");

            // --- Full disconnect: drop client 1's bridge entirely ---
            await DisconnectAsync(c1);

            // --- Client 2: a BRAND-NEW bridge reconnects and reattaches the SAME SM ---
            var c2 = await ConnectAsync(server);

            var replayed = new StringBuilder();
            var gotMarker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnOutput(object? _, WorkspaceNotificationEventArgs e)
            {
                if (e.Method != "process.output" || e.Params is not { } p) return;
                if (!p.TryGetProperty("processId", out var pid) || pid.GetString() != processId) return;
                if (!p.TryGetProperty("data", out var d)) return;
                lock (replayed)
                {
                    replayed.Append(Encoding.UTF8.GetString(Convert.FromBase64String(d.GetString()!)));
                    if (replayed.ToString().Contains(marker)) gotMarker.TrySetResult();
                }
            }
            c2.bridge.NotificationReceived += OnOutput;
            try
            {
                var reconnect = await c2.bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
                Assert.False(reconnect.IsError, $"reattach sm.connect failed: {reconnect.Error?.Message}");
                Assert.True(reconnect.Result!.Value.GetProperty("reattached").GetBoolean(),
                    "second connect to the same local URI must reattach the surviving SM");

                // Reattach the process on the NEW bridge: buffered output must replay to THIS client's
                // process.output channel.
                var attach = await c2.bridge.SendRequestAsync("process.attach",
                    new { processId, cols = 80, rows = 24 });
                Assert.False(attach.IsError, $"process.attach failed: {attach.Error?.Message}");

                // Poll (no fixed sleep) until the buffered marker arrives on the new bridge.
                var done = await Task.WhenAny(gotMarker.Task, Task.Delay(TimeSpan.FromSeconds(10)));
                Assert.True(done == gotMarker.Task,
                    $"buffered output '{marker}' did not replay to the reattached bridge; got: {replayed}");
            }
            finally
            {
                c2.bridge.NotificationReceived -= OnOutput;
                await c2.bridge.SendRequestAsync("process.kill", new { processId });
                await DisconnectAsync(c2);
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }
}
