using System.Text.Json;
using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>/health/session-capacity</c> carries the daemon's runspace count and memory, not only its
/// manager counts: the E2E runner journals it after every batch, and a manager count read after a
/// batch whose specs each reset every session says nothing about what the batch accumulated.
/// </summary>
public class DevServerDaemonCountsTests
{
    private static JsonElement Summary(string healthJson)
        => JsonSerializer.SerializeToElement(DevServer.DaemonCounts(JsonDocument.Parse(healthJson).RootElement));

    [Fact]
    public void Carries_LiveHosts_Memory_And_Resources_From_The_Daemon_Health()
    {
        var s = Summary("""
            {"status":"ok","sessionManagers":3,"detachedSessionManagers":1,
             "events":{"subscriptions":4},
             "resources":{"trackedExecutions":7,"operations":2,"fileWatches":5},
             "memory":{"workingSetBytes":314572800,"heapSizeBytes":104857600,"liveHosts":4}}
            """);

        Assert.Equal(3, s.GetProperty("sessionManagers").GetInt64());
        Assert.Equal(1, s.GetProperty("detachedSessionManagers").GetInt64());
        Assert.Equal(4, s.GetProperty("liveHosts").GetInt64());
        Assert.Equal(300, s.GetProperty("workingSetMb").GetInt64());
        Assert.Equal(100, s.GetProperty("heapMb").GetInt64());
        Assert.Equal(7, s.GetProperty("trackedExecutions").GetInt64());
        Assert.Equal(2, s.GetProperty("operations").GetInt64());
        Assert.Equal(5, s.GetProperty("fileWatches").GetInt64());
        Assert.Equal(4, s.GetProperty("eventSubscriptions").GetInt64());
    }

    [Fact]
    public void An_Older_Daemon_Without_Memory_Leaves_Those_Fields_Null()
    {
        var s = Summary("""{"status":"ok","sessionManagers":2,"detachedSessionManagers":0}""");

        Assert.Equal(2, s.GetProperty("sessionManagers").GetInt64());
        Assert.Equal(JsonValueKind.Null, s.GetProperty("liveHosts").ValueKind);
        Assert.Equal(JsonValueKind.Null, s.GetProperty("workingSetMb").ValueKind);
        Assert.Equal(JsonValueKind.Null, s.GetProperty("eventSubscriptions").ValueKind);
    }
}
