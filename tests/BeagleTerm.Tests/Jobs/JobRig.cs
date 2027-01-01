using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Jobs;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Tests.Jobs;

/// <summary>A keeper of jobs over real folders, on a test clock. <see cref="Restart"/> is the next server on the same disk.</summary>
internal sealed class JobRig : IDisposable
{
    private readonly string _root = TestTemp.CreateSubdirectory("jobs-").FullName;
    public string Cwd { get; }
    public string Temporary { get; }
    public JobStore Store { get; }
    public LifetimeStore Lifetimes { get; }
    public FakeTimeProvider Time { get; private set; } = null!;
    public JobKeeper Keeper { get; private set; } = null!;
    public List<(string Job, string? Problem)> Left { get; } = [];
    private int _next;

    public JobRig()
    {
        Cwd = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;
        Temporary = Directory.CreateDirectory(Path.Combine(_root, "tmp")).FullName;
        Store = new JobStore(Path.Combine(_root, "jobs"));
        Lifetimes = new LifetimeStore(Path.Combine(_root, "lifetimes"));
        Restart();
    }

    public void Restart()
    {
        Time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        Keeper = new JobKeeper(Store, Lifetimes, Time) { Temporary = Temporary, FreeBytes = static _ => null, Left = (job, problem) => Left.Add((job.ProcessId, problem)) };
    }

    public JobRecord Start(JobDeclaration? output = null, string? tmanRun = null) =>
        Keeper.Open($"p-{++_next}", "make", Cwd, output ?? JobDeclaration.None, tmanRun);

    public static OperationStore.Operation Over(JobRecord job, string state = OperationStore.States.Exited, int? exit = 0, string tail = "the last words") => new()
    {
        Id = OperationStore.IdForProcess(job.ProcessId), Kind = "process", ResourceId = job.ProcessId, SessionManagerId = "sm",
        Command = "make", State = state, ExitCode = exit, Tail = tail, Launched = true,
    };

    public Task EndAsync(JobRecord job, string state = OperationStore.States.Exited, int? exit = 0) =>
        Keeper.Ended(Over(job, state, exit)).WaitAsync(TestTimeouts.Hang);

    public static string Write(string folder, string name, string text = "x")
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public string[] KeptOf(JobRecord job) => Keeper.Find(job.ProcessId) is { } now ? [.. now.Kept.Select(f => f.Name)] : [];

    /// <summary>Lets time go by, a little at a time, until the handler has come that far.</summary>
    public async Task PassUntilAsync(Func<bool> reached)
    {
        for (var tries = 0; !reached(); tries++)
        {
            if (tries > 2000) throw new TimeoutException("the handler did not come that far");
            Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }
    }

    public void Dispose() => TempFolder.Delete(_root);
}
