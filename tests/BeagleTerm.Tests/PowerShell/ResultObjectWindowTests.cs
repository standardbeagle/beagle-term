using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// The count + byte window that bounds <c>$__LastObjects</c>. Tested without a runspace, the
/// same way <c>ScreenObjectStore</c> is: the policy is what the leak fix has to get right.
/// </summary>
public class ResultObjectWindowTests
{
    private static ObjectData Object(string displayName, string? payload = null)
    {
        var properties = new Dictionary<string, object?>
        {
            ["Name"] = displayName
        };
        if (payload != null)
            properties["payload"] = payload;

        return new ObjectData
        {
            Id = Guid.NewGuid().ToString(),
            TypeName = "Test.Object",
            DisplayName = displayName,
            Kind = ObjectKind.Generic,
            Properties = properties
        };
    }

    [Fact]
    public void Add_EvictsOldestWhenCountExceeded()
    {
        var window = new ResultObjectWindow(maxCount: 3, maxBytes: long.MaxValue);

        for (int i = 0; i < 5; i++)
            window.Add(Object(i.ToString()));

        Assert.Equal(3, window.Count);
        Assert.Equal(new[] { "2", "3", "4" }, window.Snapshot().Select(o => o.DisplayName).ToArray());
    }

    [Fact]
    public void Add_EvictsOldestWhenBytesExceeded()
    {
        var window = new ResultObjectWindow(maxCount: 1000, maxBytes: 20_000);

        for (int i = 0; i < 20; i++)
            window.Add(Object(i.ToString(), new string('x', 1000)));

        Assert.True(window.Count < 20, "byte budget should have evicted some objects");
        Assert.True(window.EstimatedBytes <= 20_000, $"bytes {window.EstimatedBytes} exceeded budget");
    }

    [Fact]
    public void Add_KeepsSingleObjectLargerThanTheWholeBudget()
    {
        var window = new ResultObjectWindow(maxCount: 10, maxBytes: 16);

        window.Add(Object("huge", new string('x', 10_000)));

        Assert.Equal(1, window.Count);
        Assert.True(window.EstimatedBytes > 16);
    }

    [Fact]
    public void Snapshot_IsAnIndependentCopy()
    {
        var window = new ResultObjectWindow();
        window.Add(Object("a"));

        var snapshot = window.Snapshot();
        window.Add(Object("b"));

        Assert.Single(snapshot);
        Assert.Equal(2, window.Count);
    }

    [Fact]
    public void EstimateSize_TracksStringPayload()
    {
        var small = ResultObjectWindow.EstimateSize(Object("a"));
        var large = ResultObjectWindow.EstimateSize(Object("a", new string('x', 10_000)));

        Assert.True(large > small + 10_000);
    }
}
