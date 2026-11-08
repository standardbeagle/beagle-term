using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>
/// Start-failure observability for <see cref="ControlSocket"/>.
///
/// <c>MessageRouter</c> fires <c>StartAsync</c> fire-and-forget and then unconditionally publishes
/// <c>BEAGLE_CONTROL_SOCKET</c> / <c>BEAGLE_CONTROL_KEY</c>. <c>StartAsync</c> had no guard at all
/// around its directory-create / socket-bind / info-file steps, so any failure (stale socket file,
/// permissions, an unwritable runtime dir) faulted the task unobserved — and the env vars were
/// still published, pointing at a socket that would never accept. <c>PtySession</c> propagates
/// those vars into every PTY it spawns, so every `beaglectl` call in every terminal then failed against
/// a dead path with no diagnostic anywhere.
///
/// The sibling <c>SessionServer.StartAsync</c> already logs the failing step before rethrowing;
/// this pins the same contract for <c>ControlSocket</c>, plus a queryable outcome so the caller can
/// decline to advertise a socket that never came up.
/// </summary>
[Collection("ControlDiscoverySerial")]
public class ControlSocketStartFailureTests
{
    [Fact]
    public async Task StartAsync_WhenSocketPathIsUnusable_DoesNotThrowAndReportsNotListening()
    {
        // A regular file standing where the socket's parent directory must be: CreateDirectory
        // fails, which is the shape of every real-world start failure here.
        var blocker = Path.Combine(Path.GetTempPath(), $"beagle-ctl-blocker-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(blocker, "not a directory");

        try
        {
            await using var socket = new ControlSocket(Path.Combine(blocker, "control.sock"));

            // Fire-and-forget callers cannot observe an exception, so it must not escape...
            await socket.StartAsync();

            // ...but the failure must be visible, or the caller advertises a dead socket.
            Assert.False(socket.IsListening);
        }
        finally
        {
            File.Delete(blocker);
        }
    }

    [Fact]
    public async Task StartAsync_OnSuccess_ReportsListening()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"beagle-ctl-ok-{Guid.NewGuid():N}");
        // ControlSocketInfo writes to a FIXED per-user discovery path. Redirect it, or starting a
        // socket here would overwrite the real running app's control.json with this fake path.
        var priorStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Combine(dir, "state"));
        try
        {
            await using var socket = new ControlSocket(Path.Combine(dir, "control.sock"));

            await socket.StartAsync();

            Assert.True(socket.IsListening);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", priorStateHome);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StartAsync_AfterFailure_IsNotListening_SoTheSocketIsNeverAdvertised()
    {
        var blocker = Path.Combine(Path.GetTempPath(), $"beagle-ctl-blocker-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(blocker, "not a directory");

        try
        {
            await using var socket = new ControlSocket(Path.Combine(blocker, "control.sock"));
            await socket.StartAsync();

            // Disposing a never-started socket must also be clean (the failure path leaves no
            // half-initialized listener behind).
            Assert.False(socket.IsListening);
        }
        finally
        {
            File.Delete(blocker);
        }
    }
}
