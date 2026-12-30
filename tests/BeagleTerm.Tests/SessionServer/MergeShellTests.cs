using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A console's spare shell ends, and its history joins the console's shell on the same machine (<c>sm.mergeShell</c>,
/// docs/features/cli.md). Nothing is lost on the way: a shell something runs in stays, and so does one whose history could
/// not be written.
/// </summary>
[Collection("IntegrationServer")]
public sealed class MergeShellTests : IAsyncLifetime
{
    private readonly TestTempDir _temp = TestTempDir.Create("merge-shell");
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, string> _index = new();
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private TranscriptStore _store = null!;
    private SessionManagerRegistry _registry = null!;
    private SmRpcHandler _handler = null!;

    public MergeShellTests() => _client = new(new StreamReader(new MemoryStream()),
        new StreamWriter(_output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(_temp.File("transcripts"));
        _registry = new SessionManagerRegistry(_managers, new(), _index);
        _handler = new SmRpcHandler(_registry, _store);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var sm in _managers.Values) sm.Dispose();
        await _store.DisposeAsync();
        _temp.Dispose();
    }

    private async Task<JsonElement> Merge(string spare, string into, string? names = null)
    {
        _output.SetLength(0);
        await _handler.HandleAsync("sm.mergeShell", _client, new JsonRpcRequest(1L, "sm.mergeShell",
            JsonSerializer.SerializeToElement(new { sessionId = spare, into, processIds = new[] { names ?? spare } })), CancellationToken.None);
        return Encoding.UTF8.GetString(_output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => JsonDocument.Parse(f).RootElement).Last(f => f.TryGetProperty("result", out _) || f.TryGetProperty("error", out _));
    }

    private async Task<SessionManagerInstance> Shell(string id)
    {
        var sm = new SessionManagerInstance(id, _client.Id) { IndexKey = $"key:{id}" };
        await sm.Console.BindPersistenceAsync(_store, sm.IndexKey, new TranscriptHeader { Command = "Local", DaemonInstanceId = "d-1" });
        _managers[id] = sm;
        _index[sm.IndexKey] = id;
        return sm;
    }

    private static void Ran(ConsoleProcess console, string command, string executionId, long? consoleSeq = null)
    {
        console.AppendCommand(command, executionId, consoleSeq: consoleSeq);
        console.AppendOutput($"out of {command}", executionId);
        console.AppendComplete(0, executionId);
    }

    private static List<string?> Commands(IEnumerable<HistoryEntryModel> entries) =>
        entries.Where(e => e.Kind == HistoryEntryKind.Command).Select(e => e.ExecutionId).ToList();

    private async Task<List<string?>> CommandsAfterARestart(string key)
    {
        await _store.FlushAsync();
        var next = new ConsoleProcess("next");
        await next.BindPersistenceAsync(_store, key, new TranscriptHeader { Command = "Local", DaemonInstanceId = "d-2" });
        return Commands(next.GetHistory());
    }

    [Fact]
    public async Task AnIdleSpare_JoinsItsHistory_AndEnds()
    {
        var into = await Shell("main");
        var spare = await Shell("spare");
        Ran(into.Console, "uname", "m1", consoleSeq: 1);
        Ran(spare.Console, "make", "s1", consoleSeq: 1);

        var result = (await Merge("spare", "main")).GetProperty("result");

        Assert.True(result.GetProperty("merged").GetBoolean());
        Assert.False(_managers.ContainsKey("spare"));
        var history = into.Console.GetHistory();
        Assert.Equal(["m1", "s1"], Commands(history));
        Assert.Contains(history, e => e.ExecutionId == "s1" && Equals(e.Data, "out of make"));
        // Its place in the other console's order says nothing here.
        Assert.Null(history.Single(e => e.ExecutionId == "s1" && e.Kind == HistoryEntryKind.Command).ConsoleSeq);
        Assert.Equal(history.Select(e => e.Seq).Order(), history.Select(e => e.Seq));
        Assert.Equal(["m1", "s1"], await CommandsAfterARestart("key:main"));
        Assert.Null(await _store.LoadAsync(ConsoleProcess.TranscriptKind, "key:spare"));
    }

    [Fact]
    public async Task ASpareWithWorkInIt_IsKept_AndNothingIsCopied()
    {
        var into = await Shell("main");
        var spare = await Shell("spare");
        Ran(spare.Console, "make", "s1");
        spare.SetResting("chat", resting: true);

        var result = (await Merge("spare", "main")).GetProperty("result");

        Assert.False(result.GetProperty("merged").GetBoolean());
        Assert.True(result.GetProperty("busy").GetBoolean());
        Assert.Empty(into.Console.GetHistory());
        Assert.False(spare.IsStopping);

        spare.SetResting("chat", resting: false);
        Assert.True((await Merge("spare", "main")).GetProperty("result").GetProperty("merged").GetBoolean());
        Assert.Equal(["s1"], Commands(into.Console.GetHistory()));
    }

    [Fact]
    public async Task HistoryThatCannotBeWritten_KeepsTheSpare_AndAskingAgainAddsItOnce()
    {
        var into = await Shell("main");
        var spare = await Shell("spare");
        Ran(spare.Console, "make", "s1");
        await _store.FlushAsync();
        var writes = 0;
        // The second line of three is refused: part of it is on disk already.
        _store.AppendingForTests = _ => { if (++writes == 2) throw new IOException("disk full"); };

        var error = (await Merge("spare", "main")).GetProperty("error");

        Assert.Equal("transcript-not-written", error.GetProperty("data").GetProperty("reason").GetString());
        Assert.DoesNotContain("disk full", error.GetRawText(), StringComparison.Ordinal);
        Assert.True(_managers.ContainsKey("spare"));
        Assert.False(spare.IsStopping);
        Assert.Empty(into.Console.GetHistory());

        _store.AppendingForTests = null;
        Assert.True((await Merge("spare", "main")).GetProperty("result").GetProperty("merged").GetBoolean());
        Assert.Equal(["s1"], Commands(into.Console.GetHistory()));
        Assert.Equal(["s1"], await CommandsAfterARestart("key:main"));
    }

    [Fact]
    public async Task ASpareMergedBefore_IsStillMerged_SoAskingTwiceIsSafe()
    {
        await Shell("main");
        await Shell("spare");
        Assert.True((await Merge("spare", "main")).GetProperty("result").GetProperty("found").GetBoolean());
        var again = (await Merge("spare", "main")).GetProperty("result");
        Assert.True(again.GetProperty("merged").GetBoolean());
        Assert.False(again.GetProperty("found").GetBoolean());
    }

    /// <summary>A restarted daemon knows none of the old ids. The spare's history is still on disk, so it is not merged.</summary>
    [Fact]
    public async Task ASessionThisDaemonNeverHad_IsNotSaidToBeMerged()
    {
        await Shell("main");
        var result = (await Merge("of-the-daemon-before", "main")).GetProperty("result");
        Assert.False(result.GetProperty("merged").GetBoolean());
        Assert.False(result.GetProperty("found").GetBoolean());
    }

    /// <summary>History that could not be read is not an empty history: the spare and its transcript stay.</summary>
    [Fact]
    public async Task ASpareWhoseHistoryCouldNotBeRead_IsKept_WithItsTranscript()
    {
        await Shell("main");
        Ran((await Shell("spare")).Console, "make", "s1");
        await _store.FlushAsync();
        var spare = new SessionManagerInstance("spare", _client.Id) { IndexKey = "key:spare" };
        await using (var locked = new TranscriptStore(_temp.File("transcripts"), openRead: _ => throw new IOException("in use")))
            await spare.Console.BindPersistenceAsync(locked, spare.IndexKey, new TranscriptHeader { Command = "Local", DaemonInstanceId = "d-2" });
        _managers["spare"].Dispose();
        _managers["spare"] = spare;

        var error = (await Merge("spare", "main")).GetProperty("error");

        Assert.Equal("transcript-not-written", error.GetProperty("data").GetProperty("reason").GetString());
        Assert.False(spare.Console.HoldsAll);
        Assert.True(_managers.ContainsKey("spare"));
        Assert.Equal(["s1"], await CommandsAfterARestart("key:spare"));
    }

    /// <summary>The console's shell is closed while the merge waits for it: the spare is not ended into a closed shell.</summary>
    [Fact]
    public async Task WhenTheShellItJoinsIsClosedMeanwhile_TheSpareIsKept()
    {
        var into = await Shell("main");
        var spare = await Shell("spare");
        Ran(spare.Console, "make", "s1");
        Task<JsonElement> merge;
        using (await _registry.EnterKeyLockAsync("key:main", CancellationToken.None))
        {
            merge = Merge("spare", "main");
            Assert.False(merge.IsCompleted);
            _managers.TryRemove("main", out _);
        }

        Assert.True((await merge.WaitAsync(TestTimeouts.Hang)).TryGetProperty("error", out _));
        Assert.False(spare.IsStopping);
        Assert.Empty(into.Console.GetHistory());
        into.Dispose();
    }

    [Fact]
    public async Task AShellTheCallerDoesNotName_OrAnotherClientHolds_IsKept()
    {
        await Shell("main");
        var spare = await Shell("spare");
        Assert.Equal("shell-not-named", (await Merge("spare", "main", names: "other")).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        var held = new SessionManagerInstance("held", "another-window") { IndexKey = "key:held" };
        _managers["held"] = held;
        Assert.True((await Merge("held", "main")).TryGetProperty("error", out _));
        Assert.False(held.IsStopping);
        Assert.False(spare.IsStopping);
        Assert.True((await Merge("spare", "spare")).TryGetProperty("error", out _));
    }

    /// <summary>What the user cleared in the spare does not come back in the console it joins.</summary>
    [Fact]
    public async Task WhatTheSpareHadCleared_StaysCleared()
    {
        var into = await Shell("main");
        var spare = await Shell("spare");
        Ran(spare.Console, "first", "s1");
        spare.Console.MarkExecutionsCleared(["s1"]);
        Ran(spare.Console, "make", "s2");

        await Merge("spare", "main");

        Assert.Contains("s1", ConsoleProcess.ClearedExecutionIds(into.Console.GetHistory()));
        Assert.DoesNotContain("s2", ConsoleProcess.ClearedExecutionIds(into.Console.GetHistory()));
        // A mark of the spare never hides the console's own output.
        Assert.Equal(0, ConsoleProcess.ViewClearedThroughSeq(into.Console.GetHistory()));
    }

    /// <summary>History that is not in memory any more is not in the console: the spare's transcript stays on disk.</summary>
    [Fact]
    public async Task ASpareWithOlderHistoryOnDiskOnly_KeepsItsTranscript()
    {
        await Shell("main");
        var spare = await Shell("spare");
        for (var i = 0; i < ConsoleProcess.MaxHistoryEntries + 5; i++) spare.Console.AppendOutput($"{i}");
        Assert.False(spare.Console.HoldsAll);

        Assert.True((await Merge("spare", "main")).GetProperty("result").GetProperty("merged").GetBoolean());

        Assert.NotNull(await _store.LoadAsync(ConsoleProcess.TranscriptKind, "key:spare"));
        Assert.False(_managers.ContainsKey("spare"));
    }
}
