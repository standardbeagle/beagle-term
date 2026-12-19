using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.BuildStatus;

/// <summary>
/// <c>build.status</c> — what build this daemon runs and, when a deploy pipeline says so, what is coming
/// (docs/features/build-status.md). The window's build chip renders the answer; nothing here decides anything the
/// window then re-decides: whether the pipeline's word is stale, and whether it describes the build that is running,
/// are answered here.
///
/// <para>
/// Reply: <c>{build: {version, commit, shortCommit, commitDate}, deploy: null | {source, updatedAt, stale,
/// deployedCommit, deployedAt, describesRunning, summary, changes: [...], pending: [...]}, deployError: null |
/// "unreadable" | "too-large" | "invalid" | "unsupported-version"}</c>. <c>deploy</c> is null when no pipeline
/// writes the file — a typical install, whose "what is coming" is the app's own update state.
/// </para>
/// <para>
/// <c>describesRunning</c> is whether the file's deployed commit is the commit this daemon was built from: true,
/// false, or null when either is unknown. When false the file's "new in this build" is another build's, and the
/// window says so rather than listing it.
/// </para>
/// </summary>
internal sealed class BuildStatusRpcHandler : RpcHandlerBase
{
    public const string Method = "build.status";

    /// <summary>A status the pipeline has not rewritten for this long is shown as possibly out of date.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(6);

    private readonly Func<string> _path;
    private readonly TimeProvider _time;
    private readonly BuildInfo _build;

    public BuildStatusRpcHandler(Func<string>? path = null, TimeProvider? time = null, BuildInfo? build = null)
    {
        _path = path ?? (() => BeagleTermPaths.DeployStatusPath);
        _time = time ?? TimeProvider.System;
        _build = build ?? BuildInfo.Of(typeof(BuildStatusRpcHandler).Assembly);
        Register(Method, RpcWork.Plumbing, HandleAsync);
    }

    private Task HandleAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        client.ReplyAsync(request, Answer(), ct);

    /// <summary>The reply, as the wire carries it.</summary>
    internal object Answer()
    {
        var (status, error) = DeployStatusFile.Read(_path());
        return new
        {
            build = _build.ToWire(),
            deploy = status is null ? null : DeployToWire(status),
            deployError = error,
        };
    }

    private object DeployToWire(DeployStatus s) => new
    {
        source = s.Source,
        updatedAt = Iso(s.UpdatedAt),
        stale = s.UpdatedAt is not { } at || _time.GetUtcNow() - at > StaleAfter,
        deployedCommit = s.DeployedCommit,
        deployedAt = Iso(s.DeployedAt),
        describesRunning = s.DeployedCommit is null || _build.Commit is null
            ? (bool?)null
            : BuildInfo.SameCommit(s.DeployedCommit, _build.Commit),
        summary = s.Summary,
        changes = s.Changes.Select(ChangeToWire).ToArray(),
        pending = s.Pending.Select(p => new
        {
            number = p.Change.Number,
            title = p.Change.Title,
            url = p.Change.Url,
            commit = p.Change.Commit,
            mergedAt = Iso(p.Change.MergedAt),
            state = p.State,
            reason = p.Reason,
        }).ToArray(),
    };

    private static object ChangeToWire(DeployChange c) => new
    {
        number = c.Number,
        title = c.Title,
        url = c.Url,
        commit = c.Commit,
        mergedAt = Iso(c.MergedAt),
    };

    private static string? Iso(DateTimeOffset? t) => t?.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
}
