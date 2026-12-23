using System.Text.Json;
using BeagleTerm.Formatting;
using Xunit;

namespace BeagleTerm.Tests.Formatting;

public sealed class ViewerFormatsTests
{
    private sealed record Case(string Name, string Locale, string TimeZone, string HourCycle, DateTimeOffset At, DateTimeOffset Now,
        string Time, string Clock, string ZoneLabel);
    private sealed record Vectors(Case[] Cases);

    [Fact]
    public void SharedVectors()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "BeagleTerm.sln"))) root = root.Parent;
        var text = File.ReadAllText(Path.Combine(root!.FullName, "tests", "fixtures", "formats-vectors.json"));
        var cases = JsonSerializer.Deserialize<Vectors>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Cases;
        Assert.NotEmpty(cases);
        Assert.All(cases, c =>
        {
            var (f, wrong) = ViewerFormats.From(c.Locale, c.TimeZone, c.HourCycle, 1);
            Assert.True(f is not null, $"{c.Name}: {wrong}");
            Assert.Equal((c.Name, c.Time, c.Clock, c.ZoneLabel), (c.Name, f!.Clock(c.At, c.At), f.Clock(c.At, c.Now), f.ZoneLabel(c.At)));
        });
    }

    [Fact]
    public void FromSixDaysAway_TheDateIsThere()
    {
        var f = new ViewerFormats("en-US", "America/Chicago", "h12", 7);
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("Mon 28 Dec 6:00 AM", f.Clock(now.AddDays(7), now));
    }

    [Theory]
    [InlineData("de-DE", "21.12.2026")]
    [InlineData("en-US", "12/21/2026")]
    public void Day_IsTheirsNotTheHosts(string locale, string expected) =>
        Assert.Equal(expected, new ViewerFormats(locale, "Europe/Berlin", "h23", 1).Day(new DateTimeOffset(2026, 12, 20, 23, 30, 0, TimeSpan.Zero)));

    [Theory]
    [InlineData("en-US", "h12", "1:25:30 AM UTC+5:30")]
    [InlineData("en-GB", "h23", "01:25:30 UTC+5:30")]
    [InlineData("fi-FI", "h23", "01.25.30 UTC+5:30")]
    public void ADeadline_HasItsSecondsAndZone(string locale, string clock, string expected) =>
        Assert.Equal(expected, new ViewerFormats(locale, "Asia/Kolkata", clock, 1).ExactClock(new DateTimeOffset(2026, 12, 21, 19, 55, 30, TimeSpan.Zero)));

    [Fact]
    public void TheHostsOwn_IsAlwaysAcceptable()
    {
        var h = ViewerFormats.Host();
        Assert.Equal(h, ViewerFormats.From(h.Locale, h.TimeZone, h.HourCycle, h.FirstDay).Formats);
    }
}
