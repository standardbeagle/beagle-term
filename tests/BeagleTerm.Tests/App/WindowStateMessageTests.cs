using System.Text.Json;
using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The host tells the page it was minimized (WebView2 does not mark the document hidden), and
/// page-visibility.svelte.ts reads exactly this shape: <c>window:state</c> with a boolean
/// <c>minimized</c>.
/// </summary>
public sealed class WindowStateMessageTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheMessageIsWindowStateWithABooleanMinimized(bool minimized)
    {
        using var doc = JsonDocument.Parse(AppHost.WindowStateMessage(minimized));
        Assert.Equal("window:state", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(minimized, doc.RootElement.GetProperty("payload").GetProperty("minimized").GetBoolean());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheLockIsAWindowStateThatNamesOnlyTheLock(bool locked)
    {
        using var doc = JsonDocument.Parse(AppHost.ScreenLockMessage(locked));
        Assert.Equal("window:state", doc.RootElement.GetProperty("type").GetString());
        var fact = Assert.Single(doc.RootElement.GetProperty("payload").EnumerateObject());
        Assert.Equal("locked", fact.Name);
        Assert.Equal(locked, fact.Value.GetBoolean());
    }
}
