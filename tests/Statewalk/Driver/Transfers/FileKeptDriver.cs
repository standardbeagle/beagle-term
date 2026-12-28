using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/file-kept.kdl against the daemon's look through the folder of attached files, on real files.
///
/// Bindings:
///   (start)                          the agent began an hour ago, and one file is attached
///   end, start                       what the daemon is told of the programs that run
///   month                            31 days on
///   monthHeld, monthFree             31 times: a day on, and the look the session server's timer makes
///   read                             the file's access time is set to now, as a disk does that keeps it
///   lookRecent, lookHeld, lookFree   another file is attached and given up
/// Observed: the file on the disk, and the time of its last use.
/// </summary>
sealed class FileKeptDriver : IScenarioDriver
{
    public const string Fixture = "one-file-of-an-agent";
    private static readonly byte[] Source = "the whole file"u8.ToArray();

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly Peer _window = new();
    private readonly PasteRpcHandler _daemon;
    private readonly string _path;
    private DateTime? _agent;
    private DateTime? _later;
    private bool _lookedFree;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public FileKeptDriver(string directory)
    {
        _daemon = new(Path.Combine(Directory.CreateDirectory(directory).FullName, "pasted-images"), _time)
        {
            OldestProgram = () => new[] { _agent, _later }.Min(),
        };
        _agent = Now.AddHours(-1);
        _path = AttachAsync().GetAwaiter().GetResult();
    }

    public void Dispose() { }

    private async Task<JsonElement> CallAsync(string method, JsonObject args)
        => (await Rpc.CallAsync(_daemon, _window, method, args)).GetProperty("result");

    private async Task<string> BeginAsync(int size)
        => (await CallAsync(PasteFileMethods.Begin, new JsonObject { ["name"] = "report.pdf", ["size"] = size })).GetProperty("uploadId").GetString()!;

    private async Task<string> AttachAsync()
    {
        var id = await BeginAsync(Source.Length);
        await CallAsync(PasteFileMethods.Append, new JsonObject { ["uploadId"] = id, ["offset"] = 0, ["data"] = Convert.ToBase64String(Source) });
        return (await CallAsync(PasteFileMethods.End, new JsonObject { ["uploadId"] = id })).GetProperty("path").GetString()!;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "end":
                _agent = null;
                return Reply.Done();
            case "start":
                _later = Now;
                return Reply.Done();
            case "month":
                _time.Advance(TimeSpan.FromDays(31));
                return Reply.Done();
            case "monthHeld":
            case "monthFree":
                for (var day = 0; day < 31; day++)
                {
                    _time.Advance(PasteRpcHandler.SweepEvery);
                    _daemon.SweepFiles();
                }
                _lookedFree = r.Action == "monthFree";
                return Reply.Done();
            case "read":
                File.SetLastAccessTimeUtc(_path, Now);
                return Reply.Done();
            case "lookRecent":
            case "lookHeld":
            case "lookFree":
                // A look is made once in a while only.
                _time.Advance(PasteRpcHandler.PruneEvery);
                await CallAsync(PasteFileMethods.Abort, new JsonObject { ["uploadId"] = await BeginAsync(1) });
                _lookedFree = r.Action == "lookFree";
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var there = File.Exists(_path);
        switch (machine)
        {
            case "Agent": return Reply.Ok(_agent is null ? "Ended" : "Runs");
            case "Later": return Reply.Ok(_later is null ? "None" : "Runs");
            case "Use":
                if (!there) return Reply.Ok("Over");
                var file = new FileInfo(_path);
                var used = file.LastAccessTimeUtc > file.LastWriteTimeUtc ? file.LastAccessTimeUtc : file.LastWriteTimeUtc;
                return Reply.Ok(Now - used < PasteRpcHandler.FileRetention ? "Recent" : "Old");
        }
        if (!there) return Reply.Ok(_agent is null ? "Cleared" : "Taken");
        // Reading it here would count as a use where the disk keeps that.
        var (read, written) = (File.GetLastAccessTimeUtc(_path), File.GetLastWriteTimeUtc(_path));
        var whole = (await File.ReadAllBytesAsync(_path)).AsSpan().SequenceEqual(Source);
        File.SetLastAccessTimeUtc(_path, read);
        if (File.GetLastWriteTimeUtc(_path) != written) return Reply.Fault("looking at the file changed it");
        return Reply.Ok(!whole ? "Other(not whole)" : _lookedFree ? "Left" : "There");
    }
}
