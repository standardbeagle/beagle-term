using System.Text.Json;
using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>sm:disconnect</c> forwards what the frontend NAMED to the daemon, which decides what a stop
/// ends (SessionManagerStopRule). The GUI only bounds and validates: an id it drops is an id not
/// named, which the daemon keeps — the safe side. It never forwards <c>allProcesses</c>.
/// </summary>
public sealed class SmHandlerNamedProcessIdsTests
{
    private static JsonElement Payload(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void ForwardsDistinctStrings_DropsEverythingElse()
    {
        var named = SmHandler.NamedProcessIds(Payload(new
        {
            processIds = new object?[] { "tab-1", "dp-1", "tab-1", "", 7, null, new string('x', 513), new string('y', 512) }
        }));

        Assert.Equal(new[] { "tab-1", "dp-1", new string('y', 512) }, named);
    }

    [Fact]
    public void IsBounded()
    {
        var many = Enumerable.Range(0, SmHandler.MaxNamedProcessIds + 50).Select(i => $"p-{i}").ToArray();
        Assert.Equal(SmHandler.MaxNamedProcessIds, SmHandler.NamedProcessIds(Payload(new { processIds = many })).Count);
    }

    [Fact]
    public void NamesNothing_WhenAbsentOrNotAnArray_AndIgnoresAllProcesses()
    {
        Assert.Empty(SmHandler.NamedProcessIds(Payload(new { sessionManagerId = "sm" })));
        Assert.Empty(SmHandler.NamedProcessIds(Payload(new { processIds = "tab-1", allProcesses = true })));
    }
}
