using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Every port a test fixture's compose file publishes is bound to <c>127.0.0.1</c>. Without an address docker opens it on
/// every network interface, and the fixtures' keys and passwords are in this public repository: for the length of a run,
/// anybody on the runner's network could log in.
///
/// <para>The scan accepts a block list under <c>ports:</c>, in compose's short or long syntax, and reports every other
/// spelling (an inline list, an alias, a variable for the address), so that one it cannot read does not pass.
/// <c>network_mode: host</c> is reported too: it puts every listener of the container on the host's interfaces.</para>
/// </summary>
public class FixturePortBindingInvariantTests
{
    private static readonly Regex PortsKey = new(@"(?<![\w-])ports[""']?\s*:", RegexOptions.Compiled);
    private static readonly Regex PortsBlock = new(@"^\s*[""']?ports[""']?\s*:\s*$", RegexOptions.Compiled);
    private static readonly Regex HostNetwork = new(@"(?<![\w-])network_mode[""']?\s*:\s*[""']?host\b", RegexOptions.Compiled);
    private static readonly Regex ShortOnLoopback = new(@"^-\s+[""']?127\.0\.0\.1:", RegexOptions.Compiled);
    private static readonly Regex LongOnLoopback = new(
        @"(?<![\w-])host_ip[""']?\s*:\s*[""']?127\.0\.0\.1[""']?\s*(?:$|[,}])", RegexOptions.Compiled | RegexOptions.Multiline);

    [Fact]
    public void EveryPortAFixturePublishes_IsOnLoopback()
    {
        var root = RepoRoot();
        var fixtures = Path.Combine(root, "tests", "playwright", "fixtures");
        var published = 0;
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(fixtures, "*.*", SearchOption.AllDirectories)
                     .Where(f => Path.GetExtension(f) is ".yml" or ".yaml"))
        {
            foreach (var port in PublishedPorts(File.ReadAllText(file)))
            {
                published++;
                if (!port.OnLoopback)
                    violations.Add($"{Path.GetRelativePath(root, file).Replace('\\', '/')}:{port.Line}: {port.Text}");
            }
        }

        Assert.True(published > 0, "the scan found no published port in any fixture; it no longer matches how they are written");
        Assert.True(violations.Count == 0,
            "A test fixture opens a port to the whole network. Do not use the host's network, and put 127.0.0.1 before it, one port per line under ports: " +
            "(- \"127.0.0.1:2232:22\", or host_ip: 127.0.0.1 in the long syntax):\n  " + string.Join("\n  ", violations));
    }

    [Theory]
    [InlineData("    ports:\n      - \"127.0.0.1:2232:22\"\n", 1, 0)]
    [InlineData("    ports:\n    - 127.0.0.1:60001-60010:60001-60010/udp # mosh\n", 1, 0)]
    [InlineData("    ports:\n      - target: 22\n        published: 2232\n        host_ip: 127.0.0.1\n", 1, 0)]
    [InlineData("    ports:\n      - { target: 22, host_ip: \"127.0.0.1\", published: 2232 }\n", 1, 0)]
    [InlineData("    # ports: [\"2232:22\"]\n    expose:\n      - \"22\"\n", 0, 0)]
    [InlineData("    ports:\n      - \"2232:22\"\n", 1, 1)]
    [InlineData("    ports:\n    - 2232:22\n", 1, 1)]
    [InlineData("    ports:\n      - 22\n", 1, 1)]
    [InlineData("    ports:\n      - \"0.0.0.0:2232:22\"\n", 1, 1)]
    [InlineData("    ports:\n      - \"[::]:2232:22\"\n", 1, 1)]
    [InlineData("    ports:\n      - \"${ADDRESS}:2232:22\"\n", 1, 1)]
    [InlineData("    ports:\n      # why\n\n      - \"127.0.0.1:2233:22\"\n      - \"2232:22\"\n    labels:\n      - \"x\"\n", 2, 1)]
    [InlineData("    ports:\n      - target: 22\n        published: 2232\n", 1, 1)]
    [InlineData("    ports:\n      - target: 22\n        host_ip: 0.0.0.0\n", 1, 1)]
    // One entry's address does not cover the next.
    [InlineData("    ports:\n      - target: 22\n        host_ip: 127.0.0.1\n      - target: 23\n        published: 2223\n", 2, 1)]
    [InlineData("    ports:\n      - target: 22 # host_ip: 127.0.0.1\n", 1, 1)]
    [InlineData("    ports: [\"127.0.0.1:2233:22\", \"2232:22\"]\n", 1, 1)]
    [InlineData("    ports:\n      [{ target: 22, host_ip: 127.0.0.1 }, { target: 22, published: 2223 }]\n", 1, 1)]
    [InlineData("    ports: *shared\n", 1, 1)]
    [InlineData("    network_mode: host\n", 1, 1)]
    [InlineData("    network_mode: \"service:ssh\"\n", 0, 0)]
    [InlineData("  ssh: { image: x, ports: [\"2232:22\"] }\n", 1, 1)]
    public void TheScan_FindsPublishedPorts_AndTheOnesOffLoopback(string compose, int published, int offLoopback)
    {
        foreach (var text in new[] { compose, compose.Replace("\n", "\r\n") })
        {
            var ports = PublishedPorts(text);
            Assert.Equal(published, ports.Count);
            Assert.Equal(offLoopback, ports.Count(p => !p.OnLoopback));
        }
    }

    private sealed record PublishedPort(int Line, string Text, bool OnLoopback);

    private static List<PublishedPort> PublishedPorts(string compose)
    {
        var lines = compose.Split('\n').Select(l => Regex.Replace(l, @"(^|\s)#.*$", "").TrimEnd()).ToArray();
        var found = new List<PublishedPort>();
        for (var i = 0; i < lines.Length; i++)
        {
            var onHostNetwork = HostNetwork.IsMatch(lines[i]);
            if (!onHostNetwork && !PortsKey.IsMatch(lines[i])) continue;
            if (onHostNetwork || !PortsBlock.IsMatch(lines[i]))
            {
                found.Add(new PublishedPort(i + 1, lines[i].Trim(), OnLoopback: false));
                continue;
            }

            var keyIndent = Indent(lines[i]);
            var entryIndent = -1;
            var entries = new List<(int Line, string Text)>();
            for (; i + 1 < lines.Length; i++)
            {
                var next = lines[i + 1];
                if (next.Length == 0) continue;
                var indent = Indent(next);
                var startsEntry = next[indent] == '-';
                if (indent < keyIndent || (indent == keyIndent && !startsEntry)) break;
                if (entryIndent < 0) entryIndent = indent;
                if (indent == entryIndent) entries.Add((i + 2, next.Trim()));
                else if (entries.Count > 0) entries[^1] = (entries[^1].Line, entries[^1].Text + "\n" + next.Trim());
            }
            found.AddRange(entries.Select(e => new PublishedPort(
                e.Line, e.Text.Replace("\n", ", "),
                e.Text.StartsWith('-') && (ShortOnLoopback.IsMatch(e.Text) || LongOnLoopback.IsMatch(e.Text)))));
        }
        return found;
    }

    private static int Indent(string line) => line.Length - line.TrimStart().Length;

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
