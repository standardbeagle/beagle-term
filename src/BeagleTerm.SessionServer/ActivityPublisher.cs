using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Tells a process's owner when its activity (see <see cref="ActivityClassifier"/>) changes, as a
/// <c>process.activity</c> notification — the push half of what <c>process.list</c> reports on pull.
///
/// <para>
/// The classifier is clock-dependent (a prompt only counts after the output has been quiet), so
/// nothing happens at the moment the state changes; a poll is the honest mechanism. It is bounded
/// by the classifier's own cache: a pane whose output has not changed since the last tick costs a
/// timestamp comparison, not a screen read, and nothing is sent unless the verdict moved. The
/// first verdict of a process is reported only if it is not <c>unknown</c>, so a plain shell
/// produces no traffic at all.
/// </para>
/// </summary>
internal sealed class ActivityPublisher : IDisposable
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly ProcessRpcHandler _processes;
    // processId -> the state last sent and to whom (or last seen, for a first-time unknown). Per owner:
    // a GUI that reconnects is a new owner and has heard nothing, so it is told the current state
    // again — a prompt that went unanswered while the GUI was closed must still be there on reopen.
    private static readonly ManagedProcess.Surface EmptySurface = new(null, null, null);
    private readonly Dictionary<string, (string State, string? Owner, ManagedProcess.Surface Surface)> _sent = new();
    private Timer? _timer;
    private int _polling;

    public ActivityPublisher(ProcessRpcHandler processes) => _processes = processes;

    public void Start() => _timer ??= new Timer(_ => Poll(DateTime.UtcNow), null, PollInterval, PollInterval);

    /// <summary>One tick. Public to tests so they control the clock instead of waiting on a timer.</summary>
    internal void Poll(DateTime now)
    {
        // A slow tick must not stack a second one on top of it.
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            var seen = new HashSet<string>();
            foreach (var process in _processes.LiveProcesses())
            {
                var id = process.Model.Id;
                seen.Add(id);
                // A stop that no key started (SIGTSTP from `kill`, a program suspending itself) is found
                // here; a change publishes from RefreshSuspended, an unchanged one re-checks the owner.
                if (process.UnderJobParent && !process.RefreshSuspended()) _processes.PublishSuspension(process);
                if (process.CurrentActivity(now) is not { } verdict) continue;

                _processes.TryGetOwnerClient(id, out var owner);
                var ownerId = owner?.Id;

                // A notification is news once: taken (and so forgotten) even when nobody is attached,
                // because replaying a stale "build finished" to a GUI that reconnects an hour later is noise.
                var notes = process.TakeNotifications();
                if (owner is not null)
                {
                    foreach (var (title, body) in notes)
                    {
                        _ = owner.WriteLineAsync(JsonRpcProtocol.SerializeNotification("process.notify", new
                        {
                            processId = id,
                            sessionManagerId = process.Model.SessionManagerId,
                            title,
                            body,
                        }), CancellationToken.None);
                    }
                }

                var surface = process.CurrentSurface();
                var had = _sent.TryGetValue(id, out var previous);
                if (had ? previous.State == verdict.State && previous.Owner == ownerId && previous.Surface == surface
                        : verdict.State == ActivityClassifier.Unknown && surface == EmptySurface) continue;
                _sent[id] = (verdict.State, ownerId, surface);
                if (owner is null) continue;
                var notification = JsonRpcProtocol.SerializeNotification("process.activity", new
                {
                    processId = id,
                    sessionManagerId = process.Model.SessionManagerId,
                    state = verdict.State,
                    evidence = verdict.Evidence,
                    lastOutputAt = process.LastOutputAt,
                    status = surface.Status,
                    progress = surface.Progress,
                    progressState = surface.ProgressState,
                    title = surface.Title,
                });
                _ = owner.WriteLineAsync(notification, CancellationToken.None);
            }

            // A process that is gone must not keep an entry for the daemon's lifetime.
            foreach (var id in _sent.Keys.Where(k => !seen.Contains(k)).ToList()) _sent.Remove(id);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Activity poll failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }

    public void Dispose() { _timer?.Dispose(); _timer = null; }
}
