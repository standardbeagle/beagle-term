using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Xunit;
using static BeagleTerm.Tests.Capabilities.DbRpcHandlerReviewTests;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// The time limit of db.query and db.schema: it stops the statement however busy the thread pool is, the
/// connection is free afterwards, and a slow query holds up nobody else's.
/// </summary>
public sealed class DbQueryLimitTests : IDisposable
{
    private const string Endless = "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n) SELECT max(x) FROM n";
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(100);

    private readonly TestTempDir _directory = TestTempDir.Create("db-limit");

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task AfterItsLimit_TheConnectionAnswersTheNextQuery_AndCloses()
    {
        SqliteConnection? opened = null;
        using var handler = new DbRpcHandler(path =>
        {
            opened = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            opened.Open();
            return opened;
        }, queryTimeout: Short);
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, CreateDatabase(_directory));

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(DbErrorMessages.QueryTimedOut, ErrorOf(await Ask(handler, client, output,
                DbCapabilityMethods.Query, new { connectionId = id, sql = Endless })));
        }
        var closed = await Dispatch(handler, client, output, DbCapabilityMethods.Close, new { connectionId = id });

        Assert.True(closed.TryGetProperty("result", out _), closed.ToString());
        Assert.Equal(ConnectionState.Closed, opened!.State); // nothing still leased it
    }

    /// <summary>The page shows another host's or tab's table while one query runs on.</summary>
    [Fact]
    public async Task ASlowQuery_DoesNotHoldUpAnotherConnection_AndTheCallersCancelStopsIt()
    {
        using var running = new ManualResetEventSlim();
        using var handler = new DbRpcHandler(file =>
        {
            var connection = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Pooling=False");
            connection.Open();
            connection.CreateFunction("running", () => { running.Set(); return 1; });
            return connection;
        }, queryTimeout: TestTimeouts.Hang * 2);
        await using var client = CreateClient(out var output);
        await using var other = CreateClient(out var otherOutput);
        var path = CreateDatabase(_directory);
        var id = await Connect(handler, client, output, path);
        var otherId = await Connect(handler, other, otherOutput, path);

        using var cancel = new CancellationTokenSource();
        var request = JsonRpcProtocol.TryParseRequest(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = DbCapabilityMethods.Query, @params = new { connectionId = id, sql = Endless.Replace("SELECT 1 ", "SELECT running() ") }
        }))!;
        var slow = Task.Run(() => handler.HandleAsync(DbCapabilityMethods.Query, client, request, cancel.Token));
        Assert.True(running.Wait(TestTimeouts.Hang), "the slow query never ran");

        for (var i = 0; i < 5; i++)
        {
            var quick = await Ask(handler, other, otherOutput, DbCapabilityMethods.Query,
                new { connectionId = otherId, sql = "SELECT 7" });
            Assert.True(quick.TryGetProperty("result", out _), quick.ToString());
        }
        Assert.False(slow.IsCompleted);

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>A limit is called until it is given back, and never after: the first call can be lost.</summary>
    [Fact]
    public void AnExpiredLimit_IsCalledAgain_UntilItIsGivenBack()
    {
        var limits = new QueryDeadlines();
        using var third = new ManualResetEventSlim();
        var calls = 0;
        var limit = limits.Start(TimeSpan.Zero, () =>
        {
            if (Interlocked.Increment(ref calls) == 3) third.Set();
        });
        Assert.True(third.Wait(TestTimeouts.Hang), "an expired limit was not called again");
        limit.Dispose();
        var whenGivenBack = Volatile.Read(ref calls);

        // The same thread has gone on to later limits, three calls long, and left this one alone.
        third.Reset();
        var later = 0;
        using (limits.Start(TimeSpan.Zero, () => { if (++later == 3) third.Set(); }))
            Assert.True(third.Wait(TestTimeouts.Hang));
        Assert.Equal(whenGivenBack, Volatile.Read(ref calls));
    }

    [Fact]
    public void ManyLimits_ShareOneThread_AndOneThatFailsHoldsUpNoOther()
    {
        const int count = 200;
        var threads = new ConcurrentBag<Thread>();
        var limits = new QueryDeadlines(start: thread => { threads.Add(thread); thread.UnsafeStart(); });
        using var expired = new CountdownEvent(count);
        var running = new List<IDisposable> { limits.Start(TimeSpan.Zero, () => throw new InvalidOperationException("test")) };
        for (var i = 0; i < count; i++)
        {
            var first = 1;
            running.Add(limits.Start(Short, () => { if (Interlocked.Exchange(ref first, 0) == 1) expired.Signal(); }));
        }

        Assert.True(expired.Wait(TestTimeouts.Hang));
        var only = Assert.Single(threads);
        foreach (var limit in running) limit.Dispose();

        Assert.True(only.Join(TestTimeouts.Hang), "the thread stayed with nothing to watch");
        using var again = new ManualResetEventSlim();
        using (limits.Start(TimeSpan.Zero, again.Set)) Assert.True(again.Wait(TestTimeouts.Hang));
        Assert.Equal(2, threads.Count);
    }

    /// <summary>With no thread to keep the limit the statement does not run, and the next query is not harmed.</summary>
    [Fact]
    public async Task WhenNoThreadCanBeStarted_TheQueryIsRefused_AndItsConnectionIsFree()
    {
        var refuse = true;
        using var handler = new DbRpcHandler(queryTimeout: TestTimeouts.Hang, deadlines: new QueryDeadlines(start: thread =>
        {
            if (refuse) throw new OutOfMemoryException("test");
            thread.UnsafeStart();
        }));
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, CreateDatabase(_directory));

        await Assert.ThrowsAsync<OutOfMemoryException>(() => Dispatch(handler, client, output,
            DbCapabilityMethods.Query, new { connectionId = id, sql = "SELECT 7" }));
        refuse = false;

        var next = await Dispatch(handler, client, output, DbCapabilityMethods.Query, new { connectionId = id, sql = "SELECT 7" });
        Assert.True(next.TryGetProperty("result", out _), next.ToString());
    }

    /// <summary>
    /// Another program holds the file locked. The driver waits for such a lock by itself, 30 s for each
    /// statement, and an interrupt does not end that wait. Here its wait is an hour and the lock is held
    /// until the reply is in, so only the limit can bring the reply.
    /// </summary>
    [Fact]
    public async Task ALimitStopsASchemaRead_OfALockedDatabase()
    {
        var path = CreateDatabase(_directory);
        using var handler = new DbRpcHandler(file =>
        {
            var connection = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Pooling=False;Default Timeout=3600");
            connection.Open();
            return connection;
        }, queryTimeout: Short);
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);
        using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
        writer.Open();
        using var hold = writer.CreateCommand();
        hold.CommandText = "BEGIN EXCLUSIVE";
        hold.ExecuteNonQuery();

        var reply = await Ask(handler, client, output, DbCapabilityMethods.Schema, new { connectionId = id });

        Assert.Equal(DbErrorMessages.SchemaTimedOut, ErrorOf(reply));
    }

    /// <summary>A request runs on its caller's thread to the end; here on another, so one that never ends fails its test.</summary>
    private static Task<JsonElement> Ask(DbRpcHandler handler, ServerClient client, MemoryStream output, string method, object parameters) =>
        Task.Run(() => Dispatch(handler, client, output, method, parameters)).WaitAsync(TestTimeouts.Hang);

    private static string? ErrorOf(JsonElement reply) =>
        reply.TryGetProperty("error", out var error) ? error.GetProperty("message").GetString() : $"no error: {reply}";

    private static string CreateDatabase(TestTempDir directory)
    {
        var path = Path.Combine(directory.Path, $"{Guid.NewGuid():N}.sqlite");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE sample(id INTEGER)";
        command.ExecuteNonQuery();
        return path;
    }

    /// <summary>Alone, after everything else: it takes every pool thread of the process.</summary>
    [Collection("TimingSensitive")]
    public sealed class WithoutAPoolThread : IDisposable
    {
        private readonly TestTempDir _directory = TestTempDir.Create("db-limit");

        public void Dispose() => _directory.Dispose();

        /// <summary>
        /// Every pool thread is held for as long as the query runs, so a limit that needs one never comes.
        /// The proof is an ordinary pool timer of the same length, started first: it has still not fired
        /// when the query has been stopped.
        /// </summary>
        [Fact]
        public async Task ALimitStopsTheQuery_WhileNoPoolThreadIsFree()
        {
            var limit = TimeSpan.FromMilliseconds(500);
            using var handler = new DbRpcHandler(queryTimeout: limit);
            await using var client = CreateClient(out var output);
            var id = await Connect(handler, client, output, CreateDatabase(_directory));

            JsonElement? reply = null;
            bool stopped, poolTimerFired;
            var query = new Thread(() => reply = Dispatch(handler, client, output, DbCapabilityMethods.Query,
                new { connectionId = id, sql = Endless }).GetAwaiter().GetResult()) { IsBackground = true };
            using (HeldPool.Take())
            {
                using var poolTimer = new CancellationTokenSource(limit);
                query.Start();
                stopped = query.Join(TestTimeouts.Hang);
                poolTimerFired = poolTimer.IsCancellationRequested;
            }

            Assert.True(query.Join(TestTimeouts.Hang), "the query was never stopped, not even with the pool free again");
            Assert.True(stopped, "the limit never came: it waited for a pool thread");
            Assert.False(poolTimerFired, "a pool thread was free: the test proves nothing");
            Assert.Equal(DbErrorMessages.QueryTimedOut, ErrorOf(reply!.Value));
        }
    }

    /// <summary>
    /// Every pool thread of the process, each parked in a work item that waits: no work is done, the pool is
    /// just taken. The pool is held at one thread a processor, so it cannot grow a spare one meanwhile.
    /// </summary>
    private sealed class HeldPool : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly (int Worker, int Io) _min, _max;
        private int _held;

        private HeldPool()
        {
            ThreadPool.GetMinThreads(out _min.Worker, out _min.Io);
            ThreadPool.GetMaxThreads(out _max.Worker, out _max.Io);
        }

        public static HeldPool Take()
        {
            var pool = new HeldPool();
            try
            {
                var threads = Environment.ProcessorCount;
                Assert.True(ThreadPool.SetMinThreads(threads, pool._min.Io) && ThreadPool.SetMaxThreads(threads, pool._max.Io),
                    "the pool could not be held at one thread a processor");
                // More than there are threads: one that comes back from other work is taken as well.
                for (var i = 0; i < threads * 4; i++)
                    ThreadPool.UnsafeQueueUserWorkItem(static p => { Interlocked.Increment(ref p._held); p._release.Wait(); }, pool, preferLocal: false);
                Assert.True(SpinWait.SpinUntil(() => pool.IsTaken(threads), TestTimeouts.Hang),
                    $"the pool was never taken: {pool._held} held of {ThreadPool.ThreadCount}, {threads} allowed");
                return pool;
            }
            catch
            {
                pool.Dispose();
                throw;
            }
        }

        /// <summary>
        /// The pool has all its threads, and none of them comes for the items still queued. The test host
        /// keeps a thread or two blocked itself, so the held ones alone need not add up to the whole pool.
        /// </summary>
        private bool IsTaken(int threads)
        {
            var held = Volatile.Read(ref _held);
            if (ThreadPool.ThreadCount < threads) return false;
            Thread.Sleep(200);
            return held == Volatile.Read(ref _held) && ThreadPool.PendingWorkItemCount > 0;
        }

        public void Dispose()
        {
            _release.Set(); // not disposed: a queued item may still come to it
            ThreadPool.SetMaxThreads(_max.Worker, _max.Io);
            ThreadPool.SetMinThreads(_min.Worker, _min.Io);
        }
    }
}
