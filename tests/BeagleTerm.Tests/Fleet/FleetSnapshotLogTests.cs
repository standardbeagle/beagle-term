using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The fleet snapshot's steps (docs/features/fleet-allocation.md, "The snapshot"): what changed and nothing else, held only onto the
/// revision they were made from, and never more than the snapshot itself. The page's end is <c>fleet-steps.test.ts</c>, over the same
/// <c>tests/fixtures/fleet-steps-vectors.json</c>; the rules are the model <c>fleet-snapshot-steps</c>.
/// </summary>
public class FleetSnapshotLogTests
{
    private static string Fixture(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", name));
    }

    private static byte[] Bytes(JsonNode n) => Encoding.UTF8.GetBytes(n.ToJsonString());
    private static JsonNode Wire(object o) => JsonNode.Parse(JsonRpcProtocol.SerializeValue(o))!;

    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (var c in JsonNode.Parse(Fixture("fleet-steps-vectors.json"))!["cases"]!.AsArray()) data.Add(c!["name"]!.GetValue<string>());
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void AStep_IsWhatTheVectorsSay(string name)
    {
        var c = JsonNode.Parse(Fixture("fleet-steps-vectors.json"))!["cases"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == name)!;
        var ops = FleetSnapshotLog.Diff(Bytes(c["from"]!), Bytes(c["to"]!));
        Assert.True(JsonNode.DeepEquals(c["ops"], Wire(ops)), $"{name}: {JsonRpcProtocol.SerializeValue(ops)}");
        Assert.True(JsonNode.DeepEquals(c["to"], Apply(c["from"]!, Wire(ops).AsArray())), name);
        Assert.Empty(FleetSnapshotLog.Diff(Bytes(c["to"]!), Bytes(c["to"]!)));
    }

    /// <summary>A whole snapshot changed at random, a thousand times: the steps always arrive at exactly what the daemon has.</summary>
    [Fact]
    public void Steps_OntoTheRevisionTheyWereMadeFrom_AlwaysArriveAtTheSnapshot()
    {
        var random = new Random(20261220);
        var now = JsonNode.Parse(Fixture("fleet-snapshot.v1.json"))!;
        var log = new FleetSnapshotLog();
        log.Take(Bytes(now));
        var held = now.DeepClone();
        var heldRev = log.Rev;
        for (var i = 0; i < 1000; i++)
        {
            now = now.DeepClone();
            for (var n = random.Next(1, 4); n > 0; n--) Change(now, random, i);
            log.Take(Bytes(now));
            if (random.Next(3) == 0) continue;   // a reader that skips a push and takes two steps at once
            if (log.Since(heldRev) is { } steps)
                foreach (var s in steps) held = Apply(held, Wire(s)["ops"]!.AsArray());
            else held = now.DeepClone();
            heldRev = log.Rev;
            Assert.True(JsonNode.DeepEquals(now, held), $"after change {i}");
        }
    }

    [Fact]
    public void TheLog_ReachesBackWhileTheStepsWeighLessThanTheSnapshot_AndSaysSoWhenItDoesNot()
    {
        static byte[] Content(int v) => Encoding.UTF8.GetBytes($$"""{"hosts":[],"machines":[{"name":"a","note":"{{new string('n', 400)}}","n":{{v}}}]}""");
        var log = new FleetSnapshotLog();
        Assert.Null(log.Since(0));
        Assert.True(log.Take(Content(0)));
        Assert.False(log.Take(Content(0)));   // the same content is the same revision
        Assert.Equal(1, log.Rev);
        Assert.Empty(log.Since(1)!);
        Assert.Null(log.Since(2));            // not a revision of this log yet

        for (var v = 1; v <= 50; v++) Assert.True(log.Take(Content(v)));
        Assert.Equal([50L, 51L], log.Since(49)!.Select(s => s.Rev));
        Assert.Null(log.Since(1));
        var reach = Enumerable.Range(1, 51).Count(r => log.Since(r) is not null) - 1;
        Assert.InRange(reach, 3, 12);
        Assert.True(JsonRpcProtocol.SerializeValue(log.Since(51 - reach)!).Length < Content(0).Length * 1.2);
    }

    private static void Change(JsonNode s, Random random, int i)
    {
        var name = new[] { "machines", "allocations", "agents", "hosts" }[random.Next(4)];
        var list = s[name]!.AsArray();
        switch (random.Next(5))
        {
            case 0 when list.Count > 1: list.RemoveAt(random.Next(list.Count)); break;
            case 1:
                var added = JsonNode.Parse($$"""{"name":"n{{i}}","id":"i{{i}}","machine":"m","cores":{{i}}}""")!;
                list.Insert(random.Next(list.Count + 1), added);
                break;
            case 2 when list.Count > 1:
                var moved = list[random.Next(list.Count)]!;
                list.Remove(moved);
                list.Insert(random.Next(list.Count + 1), moved);
                break;
            case 3 when list.Count > 0: list[random.Next(list.Count)]!.AsObject().Remove("cores"); break;
            default:
                if (list.Count > 0) list[random.Next(list.Count)]!["cores"] = random.Next(5);
                break;
        }
    }

    /// <summary>What a page does with the ops (fleet-steps.ts), said once more in C#.</summary>
    private static JsonNode Apply(JsonNode from, JsonArray ops)
    {
        var root = from.DeepClone();
        foreach (var op in ops)
        {
            var path = op!["p"]!.AsArray().Select(p => p!.GetValue<string>()).ToList();
            var node = root;
            for (var at = 0; ; at++)
            {
                var last = at == path.Count - 1;
                if (node is JsonArray list)
                {
                    var listPath = string.Join('.', path.Take(at));
                    var i = list.ToList().FindIndex(e => Key(listPath, e!) == path[at]);
                    if (!last) { node = list[i]!; continue; }
                    if (op["drop"] is not null) list.RemoveAt(i);
                    else if (i < 0) list.Add(op["v"]?.DeepClone());
                    else list[i] = op["v"]?.DeepClone();
                    break;
                }
                var o = node.AsObject();
                if (!last) { node = o[path[at]]!; continue; }
                if (op["order"] is JsonArray order)
                {
                    var entries = o[path[at]]!.AsArray().ToDictionary(e => Key(string.Join('.', path), e!)!, e => e!.DeepClone());
                    o[path[at]] = new JsonArray(order.Select(k => entries[k!.GetValue<string>()]).ToArray());
                }
                else if (op["drop"] is not null) o.Remove(path[at]);
                else o[path[at]] = op["v"]?.DeepClone();
                break;
            }
        }
        return root;
    }

    private static string? Key(string list, JsonNode entry) =>
        FleetSnapshotLog.KeyOf(list, JsonSerializer.SerializeToElement(entry));
}
