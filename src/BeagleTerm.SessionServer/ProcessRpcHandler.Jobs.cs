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
    /// starts it again, and says what that one said; that run's own output is gone when this returns.
    /// </summary>
    private async Task<(JobDeclaration? Output, string? Problem)> DeclareJobAsync(JsonRpcRequest request, string? continueOf, string cwd)
    {
        if (Jobs is not { } jobs) return (null, null);
        var before = continueOf is null ? null : Ledger?.Peek(continueOf)?.Relaunch;
        var launched = request.GetStringParam("launch") == "operation";
        if (!launched && before is null) return (null, null);
        if (continueOf is not null) await jobs.TakenBackAsync(continueOf).ConfigureAwait(false);
        var output = JobDeclaration.Read(launched ? request.Params : before, cwd, jobs.Temporary, out var problem);
        return (output, problem);
    }

    /// <summary>The environment of a job: every program looks for its temporary folder under one of these names.</summary>
    private static IReadOnlyDictionary<string, string>? InJobFolder(Dictionary<string, string>? env, string? folder) =>
        folder is null ? env : new Dictionary<string, string>(env ?? []) { ["TMPDIR"] = folder, ["TEMP"] = folder, ["TMP"] = folder };
}
