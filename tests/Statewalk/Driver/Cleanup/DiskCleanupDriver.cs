using System.Text.Json;
using BeagleTerm.SessionServer.Cleanup;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/disk-cleanup.kdl over the daemon's duty (DiskCleanup) with real files: one Claude transcript, the records of a BeagleTerm
/// instance and the duty's own, all in the scenario's folder; a test clock, and a host without processes.
///
/// Bindings: passes = one every ten minutes of test time; serverEndsInTheExchange = a pass until the trimmed file has the name, where
/// a line is written to the original, and a new duty on the same files; serverEndsPuttingBack = the same with an undo; the panel = a
/// record of a chat in the instance's transcripts; cannotBeRead = a damaged one; putBack = DiskCleanup.UndoAsync by the thread's id.
/// Observed: the transcript, the original's file, and the state the record says.
/// </summary>
sealed class DiskCleanupDriver(string directory) : IScenarioDriver, ICleanupHost
{
    public const string Fixture = "one-old-transcript";
    private const string Thread = "11111111-2222-4333-8444-555555555555";

    private sealed class ServerEnded : Exception;

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow.AddHours(30));
    private readonly CleanupSettings _settings = new() { Folders = [] };
    private readonly List<string> _said = ["the first word"];
    private DiskCleanup _duty = null!;
    private string _cutWhile = "never";

    private string Transcript => Path.Combine(directory, "claude", "projects", "-work", Thread + ".jsonl");
    private string Panel => Path.Combine(directory, "data", "transcripts", "pipes", "chat.jsonl");
    private string Damaged => Path.Combine(directory, "data", "transcripts", "pipes", "damaged.jsonl");
    private string Originals => Path.Combine(directory, "originals");

    public Task<Reply?> StartAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Transcript)!);
        Directory.CreateDirectory(Path.GetDirectoryName(Panel)!);
        File.WriteAllLines(Transcript,
        [
            Word(_said[0]),
            """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"Bash","input":{}}]}}""",
            $$$"""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":"{{{Long}}}"}]}}""",
        ]);
        _duty = Server();
        return Task.FromResult<Reply?>(null);
    }

    // Not the same letter again and again: the compressed original must not be next to nothing.
    private static readonly string Long = string.Concat(Enumerable.Range(0, 40_000).Select(i => $"{i * 7919 % 10_007} "));

    private static string Word(string text) => JsonSerializer.Serialize(new { type = "user", message = new { content = text } });

    public void Dispose()
    {
        _duty?.Dispose();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private DiskCleanup Server() => new(this, () => _settings,
        new OpenThreads(() => [new RecordsPlace(Path.Combine(directory, "data"), Path.Combine(directory, "data", "transcripts"))], () => [Path.Combine(directory, "claude")]),
        new CleanupPlaces(Path.Combine(directory, "disk-cleanup.json"), Path.Combine(directory, "cleanups.json"), Originals), time: _time, envMode: "auto", free: _ => long.MaxValue);

    private async Task<Reply> PassesAsync(int count)
    {
        for (var i = 0; i < count; i++)
        {
            var was = IsTrimmed;
            await _duty.PassAsync(CancellationToken.None);
            if (!was && IsTrimmed) _cutWhile = Use;
            _time.Advance(DiskCleanup.Interval);
        }
        return Reply.Done();
    }

    /// <summary>Does something in which the server ends at the exchange.</summary>
    private async Task<Reply> EndsInAsync(Func<Task> work, Action meanwhile)
    {
        _duty.Transcripts.Did = _ =>
        {
            meanwhile();
            throw new ServerEnded();
        };
        try { await work(); }
        catch (ServerEnded)
        {
            _duty.Dispose();
            _duty = Server();
            return Reply.Done();
        }
        return Reply.Fault("nothing was exchanged");
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "passesRun" or "passesRunInUse" or "passesRunUntold" or "passesRunAgain": return await PassesAsync(2);
            case "nextPassFinishes" or "nextPassFinishesBack":
                _time.Advance(DiskCleanup.Interval);
                return await PassesAsync(1);
            case "serverEndsInTheExchange":
                return await EndsInAsync(() => _duty.PassAsync(CancellationToken.None), () =>
                {
                    _cutWhile = Use;
                    Says(Directory.GetFiles(Path.GetDirectoryName(Transcript)!, "*.cleanup-old").Single(), "a late word");
                });
            case "serverEndsPuttingBack": return await EndsInAsync(() => _duty.UndoAsync(Thread, CancellationToken.None), static () => { });
            case "resumes":
                File.WriteAllText(Panel, $$"""{"beagleTranscript":1,"kind":"pipes","key":"chat","cwd":"/elsewhere"}""" + "\n"
                    + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($$"""{"type":"system","session_id":"{{Thread}}"}""")) + "\n");
                Says(Transcript, "a word of the one who came back");
                return Reply.Done();
            case "ends" or "endsTrimmed":
                File.Delete(Panel);
                if (r.Action == "ends") _time.Advance(TimeSpan.FromHours(21));
                return Reply.Done();
            case "cannotBeRead":
                File.WriteAllText(Damaged, "{");
                return Reply.Done();
            case "canBeReadAgain":
                File.Delete(Damaged);
                return Reply.Done();
            case "originalExpires":
                _time.Advance(TimeSpan.FromHours(13));
                return await PassesAsync(1);
            case "putBack":
                try { await _duty.UndoAsync(Thread, CancellationToken.None); }
                catch (CleanupRefusedException ex) { return Reply.Refused(ex.Reason, ex.Message); }
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private void Says(string file, string word)
    {
        _said.Add(word);
        File.AppendAllText(file, Word(word) + "\n");
        if (file == Transcript) File.SetLastWriteTimeUtc(file, _time.GetUtcNow().UtcDateTime);
    }

    private bool IsTrimmed => !File.ReadAllText(Transcript).Contains(Long, StringComparison.Ordinal);
    private string Use => File.Exists(Damaged) ? "unknown" : File.Exists(Panel) ? "some" : "none";

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var last = _duty.Records.LastOrDefault(r => r.State != CleanupState.TakenBack)?.State;
        var (trimmed, open) = (IsTrimmed, Use == "some" ? "Open" : "");
        var state = (last, trimmed) switch
        {
            (null, false) => Use switch { "some" => "Open", "unknown" => "Untold", _ => "Closed" },
            (CleanupState.Planned, true) => "CutOff" + open,
            (CleanupState.Trimmed, true) => "Trimmed" + open,
            (CleanupState.PuttingBack, false) => "PuttingBack",
            (CleanupState.PutBack, false) => "PutBack",
            (CleanupState.Freed, true) => "Final",
            _ => $"record {last}, trimmed {trimmed}",
        };
        // In the order they were said, and each once.
        var words = File.ReadLines(Transcript).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("message").GetProperty("content"))
            .Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!);
        // Before the exchange is finished a late word may still be in the old file only.
        var kept = state.StartsWith("CutOff", StringComparison.Ordinal) ? _said.All(w => words.Contains(w) || OldFileHas(w)) : words.Order().SequenceEqual(_said.Order());
        return Task.FromResult(Reply.Ok(state, new()
        {
            ["text"] = trimmed ? "trimmed" : "whole",
            ["original"] = Directory.Exists(Originals) && Directory.GetFiles(Originals, "*.gz").Length > 0 ? "kept" : "none",
            ["use"] = Use,
            ["cutWhile"] = _cutWhile,
            ["said"] = kept ? "all" : "lost",
        }));
    }

    private bool OldFileHas(string word) => Directory.GetFiles(Path.GetDirectoryName(Transcript)!, "*.cleanup-old").Any(f => File.ReadAllText(f).Contains(word, StringComparison.Ordinal));

    public OpenFiles Open() => new([], new HashSet<ulong>());
    public IReadOnlyList<ClaudeProcess> Claudes() => [];
    public ProcessBirth? Process(int pid) => null;
    public int? FullPercent(string path) => 10;
}
