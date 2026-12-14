using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer.BuildStatus;

/// <summary>One change: a pull request (or a bare commit) by its title.</summary>
internal sealed record DeployChange(int? Number, string Title, string? Url, string? Commit, DateTimeOffset? MergedAt);

/// <summary>A change merged but not deployed yet, with why it waits.</summary>
internal sealed record PendingChange(DeployChange Change, string State, string? Reason);

/// <summary>What the deploy pipeline says about this computer (<see cref="DeployStatusFile"/>).</summary>
internal sealed record DeployStatus(
    string? Source,
    DateTimeOffset? UpdatedAt,
    string? DeployedCommit,
    DateTimeOffset? DeployedAt,
    string? Summary,
    IReadOnlyList<DeployChange> Changes,
    IReadOnlyList<PendingChange> Pending);

/// <summary>
/// Reads the deploy status file (<see cref="Utilities.BeagleTermPaths.DeployStatusPath"/>, docs/features/build-status.md):
/// what a deploy pipeline says is coming to this computer. The pipeline writes it; the daemon only reads and checks
/// it, and the window renders what the daemon says.
///
/// <para>
/// <b>Everything in it is the pipeline's word, so everything is bounded.</b> At most <see cref="MaxBytes"/> are read
/// (checked before reading), at most <see cref="MaxItems"/> changes per list are kept, every string is trimmed of
/// control characters and capped, a link is kept only when it is http(s), and a state outside <see cref="States"/> is
/// read as <c>waiting</c>. A file that fails any of that is reported by an allowlisted code
/// (<see cref="Unreadable"/>, <see cref="TooLarge"/>, <see cref="Invalid"/>, <see cref="Unsupported"/>), never by the
/// exception's text — the detail goes to the daemon's log.
/// </para>
/// </summary>
internal static class DeployStatusFile
{
    internal const long MaxBytes = 256 * 1024;
    internal const int MaxItems = 100;
    internal const int MaxTitle = 200;
    internal const int MaxReason = 160;
    internal const int MaxSource = 80;
    internal const int SupportedVersion = 1;

    internal const string Unreadable = "unreadable";
    internal const string TooLarge = "too-large";
    internal const string Invalid = "invalid";
    internal const string Unsupported = "unsupported-version";

    /// <summary>
    /// Why a change waits. <c>waiting-ci</c>: its CI has not started (queued); <c>ci-running</c>; <c>ci-failed</c>:
    /// it will not deploy until fixed; <c>ready</c>: CI passed, waiting for the next deploy; <c>deploying</c>: being
    /// deployed now; <c>waiting</c>: anything else the pipeline did not name.
    /// </summary>
    internal static readonly IReadOnlySet<string> States =
        new HashSet<string>(StringComparer.Ordinal) { "waiting-ci", "ci-running", "ci-failed", "ready", "deploying", "waiting" };

    /// <summary>
    /// The file at <paramref name="path"/>: <c>(null, null)</c> when there is none (not configured), the status, or
    /// an allowlisted error code. Never throws.
    /// </summary>
    internal static (DeployStatus? Status, string? Error) Read(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return (null, null);
            if (info.Length > MaxBytes) return (null, TooLarge);
            string json;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                // Bounded again on the read itself: the file may have grown since the length was taken.
                var buffer = new byte[MaxBytes + 1];
                var total = 0;
                int n;
                while (total < buffer.Length && (n = stream.Read(buffer, total, buffer.Length - total)) > 0) total += n;
                if (total > MaxBytes) return (null, TooLarge);
                json = Encoding.UTF8.GetString(buffer, 0, total);
            }
            var (status, error) = Parse(json);
            // No time in the file: the file's own is the best the daemon knows of when it was written.
            if (status is { UpdatedAt: null }) status = status with { UpdatedAt = info.LastWriteTimeUtc };
            return (status, error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ServerLog.Log($"build.status: cannot read the deploy status file: {ex.GetType().Name}: {ex.Message}");
            return (null, Unreadable);
        }
    }

    /// <summary>Parses and bounds the file's text. Never throws.</summary>
    internal static (DeployStatus? Status, string? Error) Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, Invalid);
            if (root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number
                && (!v.TryGetInt32(out var version) || version != SupportedVersion))
                return (null, Unsupported);

            string? deployedCommit = null;
            DateTimeOffset? deployedAt = null;
            var changes = new List<DeployChange>();
            if (root.TryGetProperty("deployed", out var deployed) && deployed.ValueKind == JsonValueKind.Object)
            {
                deployedCommit = Commit(deployed, "commit");
                deployedAt = Time(deployed, "deployedAt");
                if (deployed.TryGetProperty("changes", out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var item in list.EnumerateArray().Take(MaxItems))
                        if (ChangeOf(item) is { } c) changes.Add(c);
            }

            var pending = new List<PendingChange>();
            if (root.TryGetProperty("pending", out var p) && p.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in p.EnumerateArray().Take(MaxItems))
                {
                    if (ChangeOf(item) is not { } c) continue;
                    var state = Text(item, "state", 32);
                    pending.Add(new PendingChange(c, state is not null && States.Contains(state) ? state : "waiting",
                        Text(item, "reason", MaxReason)));
                }
            }

            return (new DeployStatus(
                Text(root, "source", MaxSource),
                Time(root, "updatedAt"),
                deployedCommit,
                deployedAt,
                Text(root, "summary", MaxReason),
                changes,
                pending), null);
        }
        catch (JsonException ex)
        {
            ServerLog.Log($"build.status: the deploy status file is not valid JSON: {ex.Message}");
            return (null, Invalid);
        }
    }

    private static DeployChange? ChangeOf(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var title = Text(item, "title", MaxTitle);
        var commit = Commit(item, "commit");
        int? number = item.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number
            && n.TryGetInt32(out var num) && num > 0 ? num : null;
        if (title is null && number is null && commit is null) return null;
        return new DeployChange(number, title ?? (number is { } x ? $"#{x}" : commit![..7]), Link(item, "url"), commit, Time(item, "mergedAt"));
    }

    private static string? Text(JsonElement obj, string name, int max)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return null;
        var raw = el.GetString();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(Math.Min(raw.Length, max));
        foreach (var ch in raw)
        {
            if (sb.Length >= max) break;
            sb.Append(char.IsControl(ch) ? ' ' : ch);
        }
        var s = sb.ToString().Trim();
        if (raw.Length > max && s.Length > 0) s = s[..^1] + "…";
        return s.Length == 0 ? null : s;
    }

    private static string? Commit(JsonElement obj, string name) =>
        Text(obj, name, 40) is { } s && Utilities.BuildInfo.IsCommit(s) ? s.ToLowerInvariant() : null;

    private static DateTimeOffset? Time(JsonElement obj, string name) =>
        Text(obj, name, 64) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t.ToUniversalTime() : null;

    /// <summary>An absolute http(s) link, or null: the window opens it in the user's browser, so nothing else is passed on.</summary>
    private static string? Link(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            && el.GetString() is { Length: > 0 and <= 500 } s && !s.Any(char.IsControl)
            && Uri.TryCreate(s, UriKind.Absolute, out var u)
            && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) ? u.AbsoluteUri : null;
}
