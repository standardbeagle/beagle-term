using System.Text;
using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Job lifecycle events follow whoever is attached to the session manager.
///
/// <para>
/// The wiring closed over the <c>ServerClient</c> that issued the manager's first exec and was
/// never rebound, so after a reconnect every <c>job.*</c> event for the rest of the manager's life
/// was written to a dead socket — a background job finished and the GUI never heard. It was also
/// guarded by one "already wired" set per handler (<c>ps.*</c> and <c>sm.*</c>), so a manager both
/// had touched reported each event twice. It now goes through the manager's own rebinding
/// notification path and is subscribed once, by the manager.
/// </para>
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class JobNotificationRebindTests
{
    [Fact]
    public async Task JobEvents_GoToTheClientAttachedNow_Once_NotToTheFirstOneEver()
    {
        var (first, firstSink) = NewClient();
        var (second, secondSink) = NewClient();
        using var sm = new SessionManagerInstance("job-rebind", first.Id);
        sm.BindNotificationClient(first);

        // A reconnect: sm.connect reattaches the manager to the new bridge client.
        sm.Reattach(second.Id);
        sm.BindNotificationClient(second);

        sm.JobManager.StartJob("'job-rebind'");

        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while (Count(secondSink, "job.discovered") == 0 && Environment.TickCount64 < deadline)
            await Task.Delay(10);
        await Task.Delay(100); // room for a duplicate to arrive

        Assert.Equal(1, Count(secondSink, "job.discovered"));
        Assert.Equal(0, Count(firstSink, "job."));
    }

    private static int Count(MemoryStream sink, string method)
    {
        var text = Encoding.UTF8.GetString(sink.ToArray());
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line.Contains($"\"method\":\"{method}", StringComparison.Ordinal));
    }

    private static (ServerClient Client, MemoryStream Sink) NewClient()
    {
        var sink = new MemoryStream();
        var client = new ServerClient(
            new StreamReader(Stream.Null),
            new StreamWriter(sink, leaveOpen: true) { AutoFlush = true });
        return (client, sink);
    }
}
