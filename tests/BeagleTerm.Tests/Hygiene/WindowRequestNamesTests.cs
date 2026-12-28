using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// A window that reaches one session server by two names hears each of its notifications under both. What only tells it something may be relayed twice; what asks it to do
/// something must be done once, and the window knows the second kind by its name, which ends in <c>Requested</c>. So every notification the window's desktop subscription
/// handles is of one kind or the other: named so, or listed here as one that asks for nothing.
/// </summary>
public sealed partial class WindowRequestNamesTests
{
    private static readonly string[] AsksForNothing =
    [
        "desktop.changed", "events.event", "events.gap", "fleet.allocationChanged",
        // Look again at what waits: looking twice hands nothing over twice (delivery.claim, and the receiver knows what it had).
        "delivery.changed", "delivery.hostChanged",
        // A fact that only ever becomes true (FirstTaskRecord): the window asks again whether its question may show.
        // Noting it twice is noting it once.
        "firstTask.happened", "firstTask.noted",
    ];

    [GeneratedRegex("""(?:case|or)\s+"([a-zA-Z]+\.[a-zA-Z]+)"(?=\s*(?:when|or|:))""")]
    private static partial Regex Handled();

    [Fact]
    public void WhatAsksTheWindowForSomething_EndsInRequested()
    {
        var names = Directory.GetFiles(Path.Combine(RepoRoot(), "src", "BeagleTerm", "App", "Handlers"), "DaemonDesktopBackend*.cs")
            .SelectMany(f => NotificationSwitches(File.ReadAllText(f))).SelectMany(s => Handled().Matches(s).Select(m => m.Groups[1].Value)).Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.Contains("window.callRequested", names);
        Assert.Contains("events.gap", names);
        var unnamed = names.Where(n => !n.EndsWith("Requested", StringComparison.Ordinal)).Except(AsksForNothing).ToArray();
        Assert.True(unnamed.Length == 0, $"The window handles {string.Join(", ", unnamed)}. If the session server asks it to do something, end the name in Requested, " +
            "so that a window that hears it by two names does it once. If it asks for nothing, add it to AsksForNothing.");
        Assert.Empty(AsksForNothing.Except(names));
    }

    private static IEnumerable<string> NotificationSwitches(string source)
    {
        const string start = "switch (e.Method)";
        for (var at = source.IndexOf(start, StringComparison.Ordinal); at >= 0; at = source.IndexOf(start, at + 1, StringComparison.Ordinal))
        {
            var (end, depth) = (source.IndexOf('{', at), 0);
            do
            {
                if (source[end] == '{') depth++;
                else if (source[end] == '}') depth--;
                end++;
            } while (depth > 0 && end < source.Length);
            yield return source[at..end];
        }
    }

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "BeagleTerm.sln"))) return d.FullName;
        throw new DirectoryNotFoundException("BeagleTerm.sln not found above the test binaries");
    }
}
