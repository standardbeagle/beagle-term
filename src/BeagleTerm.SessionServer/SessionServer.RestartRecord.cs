using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>When the <see cref="RestartRecord"/> is written, and from what: this server's terminals and chats.</summary>
public sealed partial class SessionServer
{
    /// <summary>A burst of changes (a desktop reopening, a build's terminals) is one write.</summary>
    internal static readonly TimeSpan RestartRecordSettle = TimeSpan.FromSeconds(2);
    /// <summary>What changes without a word (a program started in a shell, a shell that does not report its folder) is caught by this.</summary>
    internal static readonly TimeSpan RestartRecordInterval = TimeSpan.FromMinutes(1);
    /// <summary>What the timer uses. Test seam (<see cref="OnlyWhenSomethingChangesForTests"/>).</summary>
    private TimeSpan _restartRecordInterval = RestartRecordInterval;

    private RestartRecord _restartRecord = null!;
    private Timer? _restartRecordTimer;
    private int _restartRecordDue;
    private readonly object _restartRecordPass = new();
    /// <summary>The conversation of an agent typed into a shell: finding it reads the agent's own folder, so not for every change.</summary>
    private readonly ConcurrentDictionary<string, (string? Conversation, long At)> _shellConversations = new(StringComparer.Ordinal);

    /// <summary>
    /// A server going down, or handing its terminals over, ends or lets go of them itself: nothing it sees then is the user's
    /// doing. And the file is the serving server's: a displaced one would write over it.
    /// </summary>
    private bool RestartRecordStands => Displaced || Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _upgrading) == 1 || HandedOver;

    private void WireRestartRecord(ShutdownLedger ledger)
    {
        _restartRecord = RestartRecord.In(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, ledgerHas: id => ledger.Peek(id) is not null,
            isLive: id => _processHandler.TryGetLiveProcess(id, out _),
            mayRun: id => LeftRunning is var left && (left.Unnamed || left.OtherVersion || left.StillRunning.Contains(id)));
        _processHandler.RestartRecord = _restartRecord;
        _processHandler.RestartFactsChanged = RestartFactsChanged;
        _processHandler.ClosedByUser = ForgetForRestart;
        _desktopHandler.LostClosedByUser = ForgetLostForRestart;
    }

    /// <summary>The first pass comes after the terminals of a crash or an upgrade were taken over, so they are never taken for lost.</summary>
    private void StartRestartRecord() =>
        _restartRecordTimer ??= new Timer(CallbackGuard.ForTimer("restart record", m => ServerLog.Log(m), WriteRestartRecord), null, RestartRecordSettle, _restartRecordInterval);

    /// <summary>No pass by the clock any more: what is written from here on was asked for by a change.</summary>
    internal void OnlyWhenSomethingChangesForTests()
    {
        _restartRecordInterval = Timeout.InfiniteTimeSpan;
        _restartRecordTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Volatile.Write(ref _restartRecordDue, 0);
    }

    /// <summary>Between reading what runs and writing it. Test seam.</summary>
    internal Action? RestartRecordReadForTests { get; set; }

    /// <summary>On the output path, under its lock: it only moves the next pass up, and a pass already due stays where it is.</summary>
    private void RestartFactsChanged()
    {
        if (_restartRecordTimer is not { } timer || Interlocked.Exchange(ref _restartRecordDue, 1) == 1) return;
        try { timer.Change(RestartRecordSettle, _restartRecordInterval); }
        catch (ObjectDisposedException) { /* going down */ }
    }

    private void ForgetForRestart(string id)
    {
        if (!RestartRecordStands) _restartRecord.Forget(id);
    }

    /// <summary>The user closed something a desktop showed. Only a terminal that is lost, and that nobody is reopening right now, is forgotten here.</summary>
    private void ForgetLostForRestart(string id)
    {
        if (!RestartRecordStands && !_processHandler.TileStarts.IsContinuing(id)) _restartRecord.ForgetLost(id);
    }

    /// <summary>One pass over what runs here. Never throws, and never logs what it read.</summary>
    internal void WriteRestartRecord()
    {
        if (RestartRecordStands) return;
        if (!Monitor.TryEnter(_restartRecordPass))
        {
            RestartFactsChanged();
            return;
        }
        try
        {
            // Before reading: a change from here on asks for another pass.
            Volatile.Write(ref _restartRecordDue, 0);
            var running = new Dictionary<string, RestartEntry>(StringComparer.Ordinal);
            foreach (var p in _processHandler.LiveProcesses())
            {
                // Output shown by another program: there is nothing here to open again.
                if (p.IsReadOnly) continue;
                try
                {
                    if (RestartEntryOf(p) is { } entry) running[p.Id] = entry;
                }
                catch (Exception ex) { ServerLog.Log($"restart-record: {Short(p.Id)} was not described ({ex.GetType().Name})"); }
            }
            foreach (var chat in _acpHandler.LiveChats())
                if (chat.ConversationKey is { } conversation) running[chat.ProcessId] = RestartEntry.OfChat(conversation);
            foreach (var gone in _shellConversations.Keys.Where(id => !running.ContainsKey(id)).ToList()) _shellConversations.TryRemove(gone, out _);
            RestartRecordReadForTests?.Invoke();
            // A stop that began meanwhile ends terminals while they are being read.
            if (!RestartRecordStands) _restartRecord.Write(running);
        }
        catch (Exception ex) { ServerLog.Log($"restart-record: the pass failed ({ex.GetType().Name})"); }
        finally { Monitor.Exit(_restartRecordPass); }
    }

    private RestartEntry? RestartEntryOf(ManagedProcess p)
    {
        // Its shell is on another computer, which this one's restart does not end; and its folder is not one of ours.
        if (ManagersToHand([p.Model.SessionManagerId]).FirstOrDefault()?.ConnectionKind == nameof(BeagleTerm.Sessions.ConnectionKind.PsRemote)) return null;
        return RestartEntry.Of(_processHandler.DescribeForHandover(p, -1, -1, screen: null), _processHandler.WorkCwdOf(p),
            _processHandler.NameOf(p.Id), p.ProgramInFront(), ConversationIn(p));
    }

    /// <summary>The conversation of a <c>/claude</c> chat, or of the Claude a shell runs; null for anything else.</summary>
    private string? ConversationIn(ManagedProcess p)
    {
        if (p.CurrentResume is { } resume && ShellAgentResume.ConversationId(resume.Argv) is { } reported) return LedgerKinds.Conversation("claude", reported);
        if (p.DetectedAgent is not "claude" || p.Model.Pid is not (> 0 and var root)) return null;
        var now = Environment.TickCount64;
        if (_shellConversations.TryGetValue(p.Id, out var known) && now - known.At < RestartRecordInterval.TotalMilliseconds) return known.Conversation;
        var argv = ShellAgentResume.Find(root, p.ProcessTable(), _processHandler.ClaudeProjectsRoot(), p.CwdReader.CwdOf, DateTime.UtcNow).Argv;
        var found = argv is null ? null : ShellAgentResume.ConversationId(argv);
        var conversation = found is null ? null : LedgerKinds.Conversation("claude", found);
        _shellConversations[p.Id] = (conversation, now);
        return conversation;
    }
}
