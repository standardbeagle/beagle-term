using BeagleTerm.SessionServer.Addons;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Tests.Addons;

/// <summary>A tman that restarts services, in memory: its runs outlive the server that started them.</summary>
internal sealed class FakeServiceRunner(FakeAddonHost host, FakeTimeProvider time) : IServiceRunner
{
    public readonly List<ServiceRun> Runs = [];
    public readonly List<string> Asked = [];
    /// <summary>The terminal a run was started in, gone with it.</summary>
    private readonly Dictionary<string, string> _terminals = [];
    private int _next;

    public bool Restarts { get; set; } = true;
    public bool Recycles { get; set; }
    public bool RestartsSoon { get; set; }
    public bool Missing { get; set; }
    /// <summary>A start with a booking becomes one of its runs.</summary>
    public bool Here { get; set; } = true;
    public bool Takes(string command, IReadOnlyList<string> args) => command != "fleet-run";
    /// <summary>How often it was asked what runs.</summary>
    public int Listed;
    /// <summary>It is asked to stop a run and does not.</summary>
    public bool FailsToStop;
    /// <summary>It does not answer.</summary>
    public bool Silent;
    /// <summary>A stop that is still going on when the call returns.</summary>
    public bool SlowStop;

    public string RunName(string service) => "bt-" + service;

    public ServiceRun Started(string service, string? terminal = null)
    {
        var run = new ServiceRun("r" + ++_next, RunName(service), true, time.GetUtcNow(), null, null, false, false, new SupervisedRun("running", null, 0, null, null, null));
        Runs.Add(run);
        if (terminal is not null) _terminals[run.Id] = terminal;
        return run;
    }

    public void Set(string id, Func<ServiceRun, ServiceRun> change)
    {
        var at = Runs.FindIndex(r => r.Id == id);
        Runs[at] = change(Runs[at]);
    }

    /// <summary>The run ends, and with it the terminal it was started in.</summary>
    public void End(string id, int? code, string state = "ended", bool loop = false, bool cut = false, string? output = null)
    {
        Set(id, r => r with
        {
            Live = false, EndedAt = time.GetUtcNow(), ExitCode = code, CrashLoop = loop, Cut = cut,
            Supervised = new SupervisedRun(state, null, loop ? 3 : 0, time.GetUtcNow(), code, output),
        });
        if (_terminals.Remove(id, out var terminal)) host.Exit(terminal, code, "tman's own words");
    }

    public Task<IReadOnlyList<ServiceRun>?> ListAsync(CancellationToken ct)
    {
        Listed++;
        return Task.FromResult<IReadOnlyList<ServiceRun>?>(Silent ? null : Runs.ToList());
    }

    public Task<bool> StopAsync(string runId, CancellationToken ct)
    {
        Asked.Add(runId);
        if (FailsToStop) return Task.FromResult(false);
        if (!SlowStop) End(runId, null, "stopped", cut: true);
        return Task.FromResult(true);
    }
}
