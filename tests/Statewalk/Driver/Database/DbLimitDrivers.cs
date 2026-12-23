using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/db-limit-race.kdl: one db.query that never ends, on the real handler and a real SQLite file. It parks at
/// <c>db.query.stepping</c>, after the handler's last look at its token and before sqlite3_step. The limit's clock is the
/// test's: it passes only when a step says so.
/// </summary>
sealed class DbLimitDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "an-endless-db-query";
    private const string Actor = "q1";
    private const string Endless = "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n) SELECT max(x) FROM n";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-23T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly SeamControl _seams = new();
    private readonly Peer _peer = new();
    private QueryDeadlines _limits = null!;
    private DbRpcHandler _handler = null!;
    private string _connection = "";
    private Flight? _flight;
    private bool _passed;

    public async Task<Reply?> StartAsync()
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "a.sqlite");
        using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE sample(id INTEGER)";
            command.ExecuteNonQuery();
        }
        _limits = new QueryDeadlines(_time);
        _handler = new DbRpcHandler(deadlines: _limits);
        var connected = await Rpc.CallAsync(_handler, _peer, DbCapabilityMethods.Connect, new JsonObject { ["path"] = path });
        if (!connected.TryGetProperty("result", out var result)) return Reply.Fault($"no database: {connected}");
        _connection = result.GetProperty("connectionId").GetString()!;
        _seams.Arm(Actor, "db.query.stepping");
        return null;
    }

    public void Dispose()
    {
        _seams.Dispose();
        // A scenario may end with the query still running: let its limit stop it, so that its thread and file are free.
        if (_flight is not null) UntilStoppedAsync().GetAwaiter().GetResult();
        _handler?.Dispose();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "send":
                _flight = Flight.Send(Actor, _handler, _peer, DbCapabilityMethods.Query,
                    new JsonObject { ["connectionId"] = _connection, ["sql"] = Endless });
                return await _seams.UntilParkedAsync(Actor, "db.query.stepping") ? Reply.Done() : Reply.Fault("q1 never reached SQLite");
            case "step":
                return _seams.Go(Actor) ? Reply.Done() : Reply.Fault("q1 was not parked");
            case "passEarly":
                _passed = true;
                _time.Advance(DbRpcHandler.DefaultQueryTimeout);
                return await LookedAsync() ? Reply.Done() : Reply.Fault("the limits' thread did not look at the clock");
            case "stepLate":
                if (!_seams.Go(Actor)) return Reply.Fault("q1 was not parked");
                await UntilStoppedAsync();
                return Reply.Done();
            case "pass":
                _passed = true;
                _time.Advance(DbRpcHandler.DefaultQueryTimeout);
                await UntilStoppedAsync();
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>A limit set after q1's has been called, so q1's, which stands before it, was called too.</summary>
    private async Task<bool> LookedAsync()
    {
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var marker = _limits.Start(TimeSpan.Zero, () => looked.TrySetResult());
        return await Task.WhenAny(looked.Task, Task.Delay(Bound)) == looked.Task;
    }

    /// <summary>Lets the clock go on until the query is answered; a query that nothing stops is seen as Running.</summary>
    private async Task UntilStoppedAsync()
    {
        var until = DateTime.UtcNow + Bound;
        while (!_flight!.Reply.IsCompleted && DateTime.UtcNow < until)
        {
            _time.Advance(QueryDeadlines.RepeatInterval);
            _limits.LookAgain();
            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Limit" => Reply.Ok(_flight is null ? "Unset" : _passed ? "Passed" : "Counting"),
        "Query" => Reply.Ok(_flight is null ? "Unsent"
            : _seams.ParkedAt(Actor) is not null ? "Ready"
            : !_flight.Reply.IsCompleted ? "Running"
            : Answer(_flight.Reply)),
        _ => Reply.Fault($"no machine {machine}"),
    });

    private static string Answer(Task<JsonElement> reply)
    {
        if (!reply.IsCompletedSuccessfully) return $"Failed({reply.Exception?.InnerException?.GetType().Name})";
        var message = reply.Result.TryGetProperty("error", out var error) ? error.GetProperty("message").GetString() : null;
        return message == DbErrorMessages.QueryTimedOut ? "TimedOut" : $"Answered({message ?? "a result"})";
    }
}

/// <summary>
/// models/db-limit-thread-race.kdl: two limits set and given back while the one thread that keeps them comes and goes.
/// The thread is the actor w1; it parks at <c>db.limits.leaving</c>, inside its lock.
///
/// <para>
/// A limit counts as set once the thread has looked at it (<see cref="LookedAsync"/>). A thread that is slow to start, or
/// to wake, could otherwise find the limit given back already and leave on its own, before the step that says so; that
/// step then waited for the lock the parked thread holds.
/// </para>
/// </summary>
sealed class DbLimitThreadDriver : IScenarioDriver
{
    public const string Fixture = "no-db-limit-set";
    private const string Watcher = "w1";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly QueryDeadlines _limits;
    private readonly Dictionary<string, Task<IDisposable>> _set = new(StringComparer.Ordinal);
    private readonly HashSet<string> _over = new(StringComparer.Ordinal);
    private Thread? _thread;
    /// <summary>Whether the thread has looked since the last limit was set. Written inside the limits' lock.</summary>
    private volatile bool _looked;

    public DbLimitThreadDriver()
    {
        _seams.Arm(Watcher, "db.limits.leaving");
        _limits = new QueryDeadlines(new Clock(this), thread =>
        {
            Volatile.Write(ref _thread, thread);
            SeamControl.Actor = Watcher;
            thread.Start(); // with the caller's flow, so the thread is w1
            SeamControl.Actor = null;
        });
    }

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public void Dispose()
    {
        _seams.Dispose();
        foreach (var limit in _set.Values)
            if (limit.Wait(Bound)) limit.Result.Dispose();
        _limits.LookAgain();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "set" or "setToo" or "setMeanwhile":
                var setting = Task.Run(() => _limits.Start(TimeSpan.FromHours(1), static () => { }));
                _set[r.Instance] = setting;
                // Behind a thread that leaves it stays blocked, however long one looks (SeamControl.Settle).
                await Task.WhenAny(setting, Task.Delay(r.Action == "setMeanwhile" ? SeamControl.Settle : Bound));
                return r.Action == "setMeanwhile" || await LookedAsync() ? Reply.Done() : Reply.Fault("the thread did not look at the limit");
            case "giveBack":
                (await _set[r.Instance]).Dispose();
                _over.Add(r.Instance);
                return Reply.Done();
            case "leave":
                _limits.LookAgain();
                return await _seams.UntilParkedAsync(Watcher, "db.limits.leaving") ? Reply.Done() : Reply.Fault("the thread did not leave");
            case "left" or "leftWithOneWaiting":
                var leaving = Volatile.Read(ref _thread);
                if (!_seams.Go(Watcher)) return Reply.Fault("the thread was not parked");
                if (!leaving!.Join(Bound)) return Reply.Fault("the thread did not end");
                await Task.WhenAny(Task.WhenAll(_set.Values), Task.Delay(Bound));
                return r.Action == "left" || await LookedAsync() ? Reply.Done() : Reply.Fault("the next thread did not look at the limit");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>
    /// Waits until the thread has looked at the limits as they are now. It looks inside the lock and gives that up only by
    /// waiting, so whoever takes the lock next (a limit given back, a look asked for) finds it waiting.
    /// </summary>
    private async Task<bool> LookedAsync()
    {
        var until = DateTime.UtcNow + Bound;
        while (!_looked)
        {
            if (DateTime.UtcNow > until) return false;
            await Task.Delay(1).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>A clock that stands still and notes who reads it: the caller that sets a limit, or the thread that looks at it.</summary>
    private sealed class Clock(DbLimitThreadDriver driver) : TimeProvider
    {
        public override long GetTimestamp()
        {
            driver._looked = Thread.CurrentThread == Volatile.Read(ref driver._thread);
            return 0;
        }
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Watcher" => Reply.Ok(_seams.ParkedAt(Watcher) is not null ? "Leaving"
            : Volatile.Read(ref _thread) is { IsAlive: true } ? "Watching" : "Absent"),
        "Limit" => Reply.Ok(!_set.TryGetValue(instance, out var limit) ? "Unset"
            : _over.Contains(instance) ? "Over"
            : limit.IsCompletedSuccessfully ? "Set" : "Waiting"),
        _ => Reply.Fault($"no machine {machine}"),
    });
}
