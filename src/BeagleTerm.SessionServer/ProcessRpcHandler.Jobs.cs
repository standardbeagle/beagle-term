using System.Text.Json;
using BeagleTerm.SessionServer.Jobs;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>An operation that is started is a job: it gets a temporary folder of its own, and a handler for its end (<see cref="JobKeeper"/>).</summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>Null where nothing keeps jobs (a handler in a test).</summary>
    internal JobKeeper? Jobs { get; set; }

    /// <summary>
    /// What a job says of its output, or null for what is no job. One that takes the place of a run that was cut off is one too, whoever
    /// starts it again, and says what that one said.
    /// </summary>
    private async Task<(JobDeclaration? Output, string? Problem)> DeclareJobAsync(JsonRpcRequest request, string? continueOf, string cwd, CancellationToken ct)
    {
        if (Jobs is not { } jobs) return (null, null);
        var before = continueOf is null ? null : Ledger?.Peek(continueOf)?.Relaunch;
        var launched = request.GetStringParam("launch") == "operation";
        if (!launched && before is null) return (null, null);
        var said = launched ? request.Params : before;
        cwd = Path.GetFullPath(cwd);
        var output = JobDeclaration.Read(said, cwd, jobs.Temporary, out var problem, runsAgain: true);
        if (output is null || before is not null) return (output, problem);
        await jobs.HandledAsync(output, ct).ConfigureAwait(false);
        output = JobDeclaration.Read(said, cwd, jobs.Temporary, out problem);
        return (output, problem);
    }

    /// <summary>
    /// Clears away the run that this one takes the place of, right before it starts: until then that run's output is all there is. Only one
    /// that is on record as cut off, and that is known not to run: a client can name any.
    /// </summary>
    private Task ClearRunBeforeAsync(string? continueOf)
    {
        if (continueOf is null || Ledger is not { } ledger) return Task.CompletedTask;
        var mayRun = ledger.MayStillRun?.Invoke(); // before the record
        return ledger.Peek(continueOf) is { Relaunch: not null } before && Runs(continueOf) != true && mayRun?.Invoke(before) != true
            ? Jobs!.TakenBackAsync(continueOf) : Task.CompletedTask;
    }

    /// <summary>The environment of a job: every program looks for its temporary folder under one of these names.</summary>
    private static IReadOnlyDictionary<string, string>? InJobFolder(Dictionary<string, string>? env, string? folder) =>
        folder is null ? env : new Dictionary<string, string>(env ?? []) { ["TMPDIR"] = folder, ["TEMP"] = folder, ["TMP"] = folder };
}
