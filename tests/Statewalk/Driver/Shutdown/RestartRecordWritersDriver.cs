using System.Collections;
using System.Reflection;
using System.Text.Json;
using BeagleTerm.SessionServer.Shutdown;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/restart-record-writers.kdl: two processes (<see cref="SecondProcess"/>), each with the RestartRecord of one server, on
/// one restart-record.json. A write is RestartRecord.Write, which parks at <c>restart-record.read</c>: it has read the file and
/// has not written it.
///
/// Bindings: …ReadsAlone, …ReadsBoth = a write until it parks; …Waits = a write that does not park; …Writes… = the parked write
/// goes on to its end, and the waiting one, when there is one, until it parks.
/// Observed: whether the lock file is held (by trying to), whose parts are in the file, and what a parked server has read: its
/// own copy of the file, a private field, since nothing outside says it.
/// </summary>
sealed class RestartRecordWritersDriver : IScenarioDriver
{
    public const string Fixture = "two-servers-one-folder";
    public const string Writer = "restart-record-writer";

    private readonly string _root;
    private readonly Dictionary<string, SecondProcess> _servers;
    private readonly Dictionary<string, string> _state = new() { ["a"] = "Idle", ["b"] = "Idle" };

    public RestartRecordWritersDriver(string root)
    {
        _root = Directory.CreateDirectory(root).FullName;
        _servers = new() { ["a"] = new(Writer, Record, "a"), ["b"] = new(Writer, Record, "b") };
    }

    private string Record => Path.Combine(_root, RestartRecord.FileName);

    public async Task<Reply> PerformAsync(Request r)
    {
        var (self, other) = r.Instance == "a" ? ("a", "b") : ("b", "a");
        switch (r.Action![1..])
        {
            case "ReadsAlone" or "ReadsBoth":
                return await TellAsync(self, "read");
            case "Waits":
                return await TellAsync(self, "wait");
            case "WritesOwn" or "WritesBoth":
                return await TellAsync(self, "write");
            case "WritesOwnToTheWaiting":
                var wrote = await TellAsync(self, "write");
                return wrote.Result == "done" ? await TellAsync(other, "look") : wrote;
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> TellAsync(string server, string what)
    {
        _state[server] = await _servers[server].AskAsync(what);
        // The product gives up after two seconds: the scenario was too slow for it, which says nothing about the file.
        return _state[server] == "GaveUp" ? Reply.Fault($"server {server} did not get the lock file in time") : Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Lock" => IsHeld() ? "Held" : "Free",
        "Part" => File.Exists(Record) && JsonDocument.Parse(File.ReadAllText(Record)).RootElement.TryGetProperty(instance[^1..], out _) ? "Present" : "Absent",
        "WriterA" or "WriterB" => _state[instance],
        _ => $"no observation for {machine}",
    }));

    private bool IsHeld()
    {
        try
        {
            using var free = new FileStream(Record + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
    }

    public void Dispose()
    {
        foreach (var server in _servers.Values) server.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>One server's process. It answers with the state it is in, in the model's words.</summary>
    public static Func<string, Task<string>> Write(string path, string instance)
    {
        const string Read = "restart-record.read";
        var seams = new SeamControl();
        seams.Arm(instance, Read);
        var record = new RestartRecord(path, _ => false, _ => false, instanceId: instance, pid: Environment.ProcessId);
        var other = instance == "a" ? "b" : "a";
        IReadOnlySet<string>? named = null;
        var write = Task.CompletedTask;
        TaskCompletionSource begun = new();
        // What an earlier look read must not be what it writes back.
        record.Peek("any");
        return async line =>
        {
            if (line is "read" or "wait")
            {
                begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
                write = SeamControl.Start(instance, () =>
                {
                    begun.TrySetResult();
                    named = record.Write(new Dictionary<string, RestartEntry> { ["p-" + instance] = new() { Shell = true } });
                    return Task.CompletedTask;
                });
            }
            if (line == "wait")
            {
                // From the moment it runs: one that a busy machine has not started yet is not one that waits for the lock.
                await begun.Task.WaitAsync(SecondProcess.Bound);
                await Task.WhenAny(write, Task.Delay(100));
            }
            else if (line == "write")
            {
                if (!seams.Go(instance)) return "NotReading";
                await write.WaitAsync(SecondProcess.Bound);
            }
            else await seams.ParkedOrEndedAsync(instance, write);
            if (write.IsCompleted) return named is null ? "GaveUp" : "Done";
            if (seams.ParkedAt(instance) is null) return "Waiting";
            var read = (IDictionary)typeof(RestartRecord).GetField("_servers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(record)!;
            return read.Contains(other) ? "SawBoth" : "SawOwn";
        };
    }
}
