using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.PtyHosting;
using BeagleTerm.Tests.Sessions;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// Which chat threads count right after another session server took over (docs/design/chat-threads.md §3.8). Two daemons over one
/// state root, with the threads' CLIs in a PTY host, which alone hands a chat over. Every order of rests and restarts: statewalk
/// model <c>thread-slot</c>.
/// </summary>
[Trait("Category", "Integration")]
[Collection("PtyHost")]
public sealed class ThreadRestartSlotTests : IAsyncLifetime
{
    private const string NeedsLinux = "live upgrade is Linux-only in this build";

    private readonly TestTempDir _temp = TestTempDir.Create("thread-restart");
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow.AddHours(-1));
    /// <summary>What the processes of a thread have used of this host, by pid.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TimeSpan> _cpu = new();
    private readonly List<Daemon> _daemons = [];
    private readonly List<string> _chats = [];

    private sealed record Started(string Id, int Pid);

    public Task InitializeAsync()
    {
        if (CanRun) PtyHostRouting.Configure(PtyHostTests.NewOptions(_temp.File("r")));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (_daemons.Count > 0)
            {
                await using var client = await DaemonWireClient.ConnectAsync(_daemons[^1]);
                foreach (var id in _chats) await client.RequestAsync("process.kill", new { processId = id });
            }
        }
        finally
        {
            foreach (var daemon in _daemons) await daemon.DisposeAsync();
            await PtyHostRouting.ResetForTestsAsync();
            _temp.Dispose();
        }
    }

    private static bool CanRun => OperatingSystem.IsLinux() && File.Exists("/bin/bash");

    [SkippableFact]
    public async Task After_a_restart_only_the_thread_that_works_counts()
    {
        Skip.IfNot(CanRun, NeedsLinux);
        var donor = await StartAsync(Wired(Daemon.CreateIsolatedForTests()));
        var threads = await StartThreadsAsync(donor, 3);
        var (waits, asks, works) = (threads[0], threads[1], threads[2]);
        await WaitsForAJobAsync(donor, waits);
        await AsksAsync(donor, asks);
        await WorksAsync(donor, works);
        await PassAsync(donor, TimeSpan.FromMinutes(16));
        Assert.Equal((true, true, false), (IsFree(donor, waits), IsFree(donor, asks), IsFree(donor, works)));
        Assert.Equal(1, donor.BacklogForTests.ThreadCount);

        var successor = await UpgradeAsync(donor);

        Assert.Equal(1, successor.BacklogForTests.ThreadCount); // at once, from what the donor kept
        Assert.Equal((true, true, false), (IsFree(successor, waits), IsFree(successor, asks), IsFree(successor, works)));
        await successor.ProcessHandlerForTests.TickThreadRestsAsync();
        Assert.Equal(1, successor.BacklogForTests.ThreadCount); // and from what it sees itself
    }

    [SkippableFact]
    public async Task A_grace_under_way_goes_on_and_a_thread_that_worked_meanwhile_counts()
    {
        Skip.IfNot(CanRun, NeedsLinux);
        var donor = await StartAsync(Wired(Daemon.CreateIsolatedForTests()));
        var threads = await StartThreadsAsync(donor, 2);
        var (asks, waits) = (threads[0], threads[1]);
        await AsksAsync(donor, asks);
        await WaitsForAJobAsync(donor, waits);
        await PassAsync(donor, TimeSpan.FromMinutes(10));
        Assert.Equal((false, true), (IsFree(donor, asks), IsFree(donor, waits)));
        var rested = donor.BacklogForTests.RestOf(asks.Id)!.SeenAt;

        // The CPU first: the donor may look at any moment, and a look at the new time with the old CPU says quiet.
        _cpu[waits.Pid] = TimeSpan.FromMinutes(1); // its job ran here while the servers changed
        _clock.Advance(TimeSpan.FromMinutes(1));
        var successor = await UpgradeAsync(donor);

        Assert.Equal((false, false), (IsFree(successor, asks), IsFree(successor, waits)));
        Assert.Equal(2, successor.BacklogForTests.ThreadCount);
        Assert.Equal(rested, successor.BacklogForTests.RestOf(asks.Id)!.SeenAt);
        await PassAsync(successor, TimeSpan.FromMinutes(5)); // sixteen since it asked, and five here
        Assert.True(IsFree(successor, asks));
    }

    [SkippableFact]
    public async Task A_thread_taken_over_late_after_a_crash_finds_its_free_slot()
    {
        Skip.IfNot(CanRun, NeedsLinux);
        var first = await CrashRecoveryTests.StartAsync(Wired(Daemon.CreateIsolatedForTests()));
        var threads = await StartThreadsAsync(first, 3);
        var (waits, works, late) = (threads[0], threads[1], threads[2]);
        await WaitsForAJobAsync(first, waits);
        await WorksAsync(first, works);
        await WorksAsync(first, late);
        await PassAsync(first, TimeSpan.FromMinutes(5));
        Assert.Equal((true, 2), (IsFree(first, waits), first.BacklogForTests.ThreadCount));
        using (var limit = new CancellationTokenSource(TestTimeouts.Hang))
        {
            // What the next server goes by: a note from before the thread was seen to be quiet can't vouch for it.
            do await first.WriteCrashNotesAsync();
            while (await CrashRecoveryTests.ListedAsync(waits.Id, limit.Token) is not { Note.Process.Rest.Host.QuietSince: not null });
        }
        await CrashRecoveryTests.CrashAsync(first);

        var silent = true;
        var next = Wired(Daemon.CreateSuccessorForTests(first));
        next.CrashRecoveryWait = TimeSpan.Zero;
        next.UnansweredForTests = id => id != works.Id && Volatile.Read(ref silent);
        await CrashRecoveryTests.StartAsync(next);
        await next.ProcessHandlerForTests.TickThreadRestsAsync(); // looks without it, and keeps its row
        Assert.False(next.ProcessHandlerForTests.TryGetLiveProcess(waits.Id, out _));
        Assert.True(IsFree(next, waits), $"kept without its terminal: {next.BacklogForTests.RestOf(waits.Id)}");
        Assert.Equal(1, next.BacklogForTests.ThreadCount);

        Volatile.Write(ref silent, false);
        await CrashRecoveryTests.TakenOverAsync(next).WaitAsync(TestTimeouts.Hang);

        Assert.True(next.ProcessHandlerForTests.TryGetLiveProcess(waits.Id, out _));
        Assert.True(IsFree(next, waits), $"kept: {next.BacklogForTests.RestOf(waits.Id)}; read: {next.ProcessHandlerForTests.BacklogFactsOf(waits.Id)}");
        Assert.Equal(2, next.BacklogForTests.ThreadCount);
    }

    // ---- the daemons ----

    private Daemon Wired(Daemon daemon)
    {
        _daemons.Add(daemon);
        daemon.ProcessHandlerForTests.ActivityClock = _clock;
        daemon.ProcessHandlerForTests.HostCpuOverride = pids => _cpu.GetValueOrDefault(pids[0]);
        daemon.BacklogForTests.MaxRunning = 10;
        return daemon;
    }

    private static async Task<Daemon> StartAsync(Daemon daemon)
    {
        await daemon.StartAsync();
        return daemon;
    }

    private async Task<Daemon> UpgradeAsync(Daemon donor)
    {
        var successor = Wired(Daemon.CreateSuccessorForTests(donor));
        Task? adoption = null;
        var outcome = await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None);
        Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
        await adoption!.WaitAsync(TestTimeouts.Hang);
        return successor;
    }

    private static bool IsFree(Daemon daemon, Started thread) => daemon.BacklogForTests.RestOf(thread.Id) is { Free: true };

    /// <summary>Two looks, for telling a quiet agent takes two, and one after <paramref name="time"/>.</summary>
    private async Task PassAsync(Daemon daemon, TimeSpan time)
    {
        var processes = daemon.ProcessHandlerForTests;
        await processes.TickThreadRestsAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await processes.TickThreadRestsAsync();
        _clock.Advance(time - TimeSpan.FromMinutes(1));
        await processes.TickThreadRestsAsync();
    }

    // ---- the threads ----

    /// <summary>A claude that ends every turn at once, and one that is told to hang never.</summary>
    private const string Claude = """
        #!/bin/bash
        id=$(printf '00000000-0000-4000-8000-%012d' $$)
        while IFS= read -r line; do
          case "$line" in
            *hang*) ;;
            *'"user"'*)
              echo '{"type":"system","subtype":"init","session_id":"'$id'"}'
              echo '{"type":"result","subtype":"success","is_error":false,"result":"ok","session_id":"'$id'"}' ;;
          esac
        done
        """;

    /// <summary>A chat in the middle of a turn, and <paramref name="count"/> messages typed in it that each run in a thread, their first turns over.</summary>
    private async Task<List<Started>> StartThreadsAsync(Daemon daemon, int count)
    {
        var claude = _temp.File("claude");
        await File.WriteAllTextAsync(claude, Claude + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var repo = Directory.CreateDirectory(_temp.File("app")).FullName;
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "a\n");
        await GitAsync(repo, "init", "-q", "-b", "main");
        await GitAsync(repo, "add", "a.txt");
        await GitAsync(repo, "commit", "-q", "-m", "first");

        await using var client = await DaemonWireClient.ConnectAsync(daemon);
        var sm = Ok(await client.RequestAsync("sm.connect", new { connectionKind = "local" })).GetProperty("sessionManagerId").GetString()!;
        async Task<Started> SpawnAsync(string? threadOf, string? threadItem)
        {
            var spawned = Ok(await client.RequestAsync("process.spawn", new
            {
                sessionManagerId = sm, command = claude, args = new[] { "--input-format", "stream-json", "--output-format", "stream-json" },
                usePty = false, cols = 80, rows = 24, cwd = repo, threadOf, threadItem,
            }));
            var started = new Started(spawned.GetProperty("processId").GetString()!, spawned.GetProperty("pid").GetInt32());
            _chats.Add(started.Id);
            return started;
        }

        var chat = await SpawnAsync(null, null);
        await PromptAsync(client, chat.Id, "hang");
        var threads = new List<Started>();
        for (var n = 1; n <= count; n++)
        {
            var added = Ok(await client.RequestAsync("process.queue", new { processId = chat.Id, op = "add", text = "work " + n }));
            var item = added.GetProperty("queue").GetProperty("items")[0].GetProperty("id").GetString()!;
            Ok(await client.RequestAsync("process.queue", new { processId = chat.Id, op = "thread", itemId = item }));
            await UntilAsync(() => LastQueue(client, chat.Id) is { } q && q.GetProperty("items").EnumerateArray()
                .Any(i => i.TryGetProperty("thread", out var t) && t.ValueKind == JsonValueKind.Object), "the thread's folder");
            var thread = await SpawnAsync(chat.Id, item);
            await UntilAsync(() => LastQueue(client, chat.Id) is { } q && q.GetProperty("threads").EnumerateArray()
                .Any(t => t.GetProperty("chatId").GetString() == thread.Id && t.GetProperty("result").ValueKind == JsonValueKind.Object), "the thread's first result");
            threads.Add(thread);
        }
        foreach (var id in _chats) await client.RequestAsync("process.detach", new { processId = id });
        return threads;
    }

    private Task WaitsForAJobAsync(Daemon daemon, Started thread) => StopAsync(daemon, thread, "The suite runs elsewhere.",
        new { id = "b1", type = "shell", status = "running", description = "suite" });

    private Task AsksAsync(Daemon daemon, Started thread) => StopAsync(daemon, thread, "Which one should I merge?");

    /// <summary>What the agent's Stop hook reports, on the agent's own connection.</summary>
    private async Task StopAsync(Daemon daemon, Started thread, string said, params object[] tasks)
    {
        await using var agent = await DaemonWireClient.ConnectAsync(daemon);
        Ok(await agent.RequestAsync("process.reportActivity", new
        {
            processId = thread.Id, callerToken = ProcessTokens.Issue(thread.Id), hook = ClaudeHookScope.Agent, @event = "Stop",
            state = ActivityClassifier.Idle, lifecycle = "hook:Stop", at = _clock.GetUtcNow().ToUnixTimeMilliseconds(),
            background = new { tasks, wakeups = 0, said },
        }));
    }

    private static async Task WorksAsync(Daemon daemon, Started thread)
    {
        await using var window = await DaemonWireClient.ConnectAsync(daemon);
        Ok(await window.RequestAsync("process.attach", new { processId = thread.Id, cols = 80, rows = 24 }));
        await PromptAsync(window, thread.Id, "hang");
        Ok(await window.RequestAsync("process.detach", new { processId = thread.Id }));
    }

    private static async Task PromptAsync(DaemonWireClient client, string id, string text)
    {
        var line = JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = text } }) + "\n";
        Ok(await client.RequestAsync("process.input", new { processId = id, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(line)), turnStart = true }));
    }

    private static JsonElement? LastQueue(DaemonWireClient client, string id) => client.Notifications()
        .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == "process.queue" && e.GetProperty("params").GetProperty("processId").GetString() == id)
        .Select(e => (JsonElement?)e.GetProperty("params").GetProperty("queue")).LastOrDefault();

    private static async Task GitAsync(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args],
            CancellationToken.None, new ProcessRunner.Options { Timeout = TestTimeouts.Hang, NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
    }

    private static JsonElement Ok(JsonElement reply)
    {
        Assert.True(reply.TryGetProperty("result", out var result), reply.ToString());
        return result.Clone();
    }

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        using var limit = TestTimeouts.HangToken();
        while (!done())
        {
            if (limit.IsCancellationRequested) throw new TimeoutException($"Timed out waiting for {what}");
            await Task.Delay(20, CancellationToken.None);
        }
    }
}
