using System.Net;
using System.Net.Sockets;
using Xunit;
using BeagleTerm.Tests.Helpers;

// 'SessionServer' is both a namespace (BeagleTerm.SessionServer) and the daemon class within it,
// so alias the type to avoid the namespace/type ambiguity (CS0118).
using SessionServerHost = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Verifies the SessionServer's idle self-shutdown (the --idle-shutdown flag): the server exits
/// when no client has been connected for the configured window, but stays up while a client is
/// connected. This is the orphan-guard for a persistent local daemon after a hard GUI crash.
/// </summary>
[Trait("Category", "Integration")]
public class IdleShutdownTests
{
    [Fact]
    public async Task IdleShutdown_FiresWhenNoClientEverConnects()
    {
        var server = new SessionServerHost(9105);
        await server.StartLocalAsync();
        try
        {
            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.EnableIdleShutdown(TimeSpan.FromSeconds(2), () => fired.TrySetResult());

            // No client connects → the watchdog must invoke the shutdown callback. It does so after
            // the window plus a couple of poll periods; the wait is the hang bound, so a loaded
            // machine that runs the watchdog late is not mistaken for one that never fires.
            var timeout = TestTimeouts.Hang;
            try
            {
                await fired.Task.WaitAsync(timeout);
            }
            catch (TimeoutException)
            {
                Assert.Fail($"Idle self-shutdown did not fire with zero clients within {timeout}");
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task IdleShutdown_DoesNotFireWhileClientConnected()
    {
        var server = new SessionServerHost(9106);
        await server.StartLocalAsync();
        using var client = await UdsTestClient.ConnectAsync(server.LocalSocketPath);

        try
        {
            // A finished connect() is not a registered client: the kernel completes it from the listen backlog,
            // before the daemon's accept loop has taken the socket and counted it. Arming first raced that: when the
            // accept ran later than the first idle check (1s here; a loaded Windows CI runner, once), the daemon had
            // never seen a client and fired correctly, for a client it did not have yet. A reply proves it has one.
            await using (var writer = new StreamWriter(client, leaveOpen: true) { AutoFlush = true })
                await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"health\"}");
            using (var reader = new StreamReader(client, leaveOpen: true))
                Assert.NotNull(await reader.ReadLineAsync().WaitAsync(TestTimeouts.Hang));

            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.EnableIdleShutdown(TimeSpan.FromSeconds(1), () => fired.TrySetResult());

            // An open client connection keeps the server alive — idle must NOT fire across
            // several windows while it stays connected.
            // This delay intentionally models the elapsed observation interval: the assertion is
            // that the callback remains absent across several idle windows, not that some other
            // readiness signal eventually arrives.
            var observationInterval = TimeSpan.FromSeconds(4);
            var completed = await Task.WhenAny(fired.Task, Task.Delay(observationInterval));
            Assert.True(completed != fired.Task, "Idle self-shutdown fired despite a connected client");
        }
        finally
        {
            client.Close();
            await server.DisposeAsync();
        }
    }
}
