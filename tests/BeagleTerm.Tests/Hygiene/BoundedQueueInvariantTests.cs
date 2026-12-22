using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// No queue in <c>src</c> uses <c>BoundedChannelFullMode.DropWrite</c> or <c>DropNewest</c>. In those modes <c>TryWrite</c>
/// answers <c>true</c> for the item it drops, so whatever the caller does about a full queue never happens: a server log
/// that counted no lost lines, an event subscriber never told of its gap, a phone never disconnected as too slow. With
/// <c>Wait</c>, <c>TryWrite</c> is as immediate and answers <c>false</c>.
/// </summary>
public class BoundedQueueInvariantTests
{
    [Fact]
    public void NoQueue_SaysItTookWhatItDropped()
    {
        var src = Path.Combine(RepoRoot(), "src");
        var found = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: Path.GetRelativePath(src, f), Line: i + 1, Text: line)))
            .Where(l => l.Text.Contains("BoundedChannelFullMode.DropWrite", StringComparison.Ordinal)
                        || l.Text.Contains("BoundedChannelFullMode.DropNewest", StringComparison.Ordinal))
            .Select(l => $"{l.File}:{l.Line}").ToList();
        Assert.True(found.Count == 0, "TryWrite on these queues answers true for what it drops; use BoundedChannelFullMode.Wait and act on false: " +
                                      string.Join(", ", found));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
