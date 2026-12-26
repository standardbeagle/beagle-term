using System.Collections.Concurrent;
using System.Management.Automation;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.RemoteTerminals;

/// <summary>Whether the other computer answers: since when it does not, and why if that is known.</summary>
internal readonly record struct RemoteLink(DateTimeOffset? SilentSince, string? Because, bool SignInRefused);

/// <summary>
/// One session on another computer and the terminals in it. One worker makes every request, since the session runs one at a time;
/// everything else only leaves work for it.
///
/// <para>A request that fails is made again: a start by the terminal's id, an input by its number, so neither is carried out
/// twice. While the other computer is silent, that is said (<see cref="Link"/>) and nothing ends. When it answers and no longer
/// has the session, the terminals are lost and say so; a new session is never passed off as the old one. A refused sign-in is not
/// tried again by itself, which could lock the account: it waits for the user's next connect.</para>
///
/// <para>Model: tests/Statewalk/models/checked/remote-terminal-holder.kdl.</para>
/// </summary>
internal sealed class RemoteTerminalConnection : IAsyncDisposable
{
    /// <summary>How often the other computer hears that somebody is here (it stops sending after 10 s without).</summary>
    internal static readonly TimeSpan HeardEvery = TimeSpan.FromSeconds(3);

    /// <summary>Output taken here that it is told of at once: a quarter of what it sends ahead.</summary>
    internal const int HeardAfterBytes = 64 * 1024;

    /// <summary>A request without an answer for this long makes the connection silent.</summary>
    internal static readonly TimeSpan SilentAfter = TimeSpan.FromSeconds(5);

    /// <summary>A request without an answer for this long is given up, and the session picked up again.</summary>
    internal static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(4);

    /// <summary>How long the holder stays for telling a silent computer that a terminal was closed.</summary>
    internal static readonly TimeSpan EndsTriedFor = TimeSpan.FromMinutes(10);

    internal static readonly TimeSpan OpenWithin = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan[] TryAgainAfter =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    private readonly Action<string> _log;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private readonly SemaphoreSlim _work = new(0, 1);
    private readonly ConcurrentDictionary<string, RemotePtyConnection> _terminals = new();
    private readonly ConcurrentQueue<Opening> _openings = new();
    private readonly ConcurrentQueue<string> _ends = new();
    private readonly object _linkLock = new();
    private readonly ITimer _silenceWatch;
    private readonly Task _worker;
    private IRemoteTarget? _target;
    private RemoteTargetInfo? _info;
    private RemoteLink _link;
    private long _askedAt;
    private long _heardAt;
    private long _lastEndAt;
    private int _failures;
    private bool _pickUpAgain;
    // Under _linkLock: a new password that comes while the old one is being refused must not be left unused.
    private string? _signInRefused;
    private int _signInNo;
    private TaskCompletionSource? _pickedUp;

    private sealed record Opening(RemotePtyConnection Terminal, string CommandLine, string? Folder, int Cols, int Rows)
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public RemoteTerminalConnection(string hostLabel, Action<string> log, TimeProvider? clock = null)
    {
        HostLabel = hostLabel;
        _log = log;
        _clock = clock ?? TimeProvider.System;
        _silenceWatch = _clock.CreateTimer(CallbackGuard.ForTimer("remote terminal silence watch", log, LookForSilence, _clock), null,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        _worker = Task.Run(RunAsync);
    }

    public string HostLabel { get; }

    public RemoteLink Link { get { lock (_linkLock) return _link; } }

    /// <summary>A closed terminal's program may still run there: worth staying for, for a while.</summary>
    public bool Busy => !_ends.IsEmpty && _clock.GetElapsedTime(Volatile.Read(ref _lastEndAt)) < EndsTriedFor;

    /// <summary>
    /// Opens the session with <paramref name="dial"/>, or gives what is known of the one that is open. One whose sign-in was refused
    /// is tried once more, with <paramref name="credential"/>, and the outcome waited for.
    /// </summary>
    public async Task<RemoteTargetInfo> ConnectAsync(Func<IRemoteTarget> dial, PSCredential? credential, CancellationToken ct)
    {
        while (true)
        {
            var (info, pickedUp) = await ConnectOrFindAsync(dial, credential, ct).ConfigureAwait(false);
            if (info is not null) return info;
            await pickedUp!.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<(RemoteTargetInfo? Info, Task? PickedUp)> ConnectOrFindAsync(Func<IRemoteTarget> dial, PSCredential? credential, CancellationToken ct)
    {
        await _connecting.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _target) is { } open && _info is { } known)
            {
                Task pickedUp;
                lock (_linkLock)
                {
                    if (open.SignInWith(credential)) _signInNo++;
                    if (_signInRefused is null) return (known, null);
                    _signInRefused = null;
                    _pickedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    pickedUp = _pickedUp.Task;
                }
                Kick();
                return (null, pickedUp);
            }
            var target = dial();
            try
            {
                target.Output = OnOutput;
                _info = await target.OpenAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await target.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            Volatile.Write(ref _target, target);
            Kick();
            return (_info, null);
        }
        finally
        {
            _connecting.Release();
        }
    }

    /// <summary>Starts a program in a terminal there.</summary>
    public async Task<RemotePtyConnection> OpenAsync(string commandLine, string? folder, int cols, int rows, CancellationToken ct)
    {
        if (Volatile.Read(ref _target) is null) throw new RemoteTerminalRefusedException("NotConnected", $"There is no connection to {HostLabel}.");
        if (SignInRefused is { } refused) throw new RemoteTerminalRefusedException(nameof(PsRemoteFailure.AuthFailed), refused);
        var terminal = new RemotePtyConnection(this, Guid.NewGuid().ToString("N"), cols, rows);
        var opening = new Opening(terminal, commandLine, folder, cols, rows);
        _terminals[terminal.Id] = terminal; // before it starts: its first output may come before the answer
        _openings.Enqueue(opening);
        Kick();
        try
        {
            await opening.Done.Task.WaitAsync(OpenWithin, _clock, ct).ConfigureAwait(false);
            return terminal;
        }
        catch (Exception ex)
        {
            // It may be running there all the same: its end is asked for like any other's.
            opening.Done.TrySetCanceled(CancellationToken.None);
            terminal.Dispose();
            if (ex is TimeoutException) throw new RemoteTerminalRefusedException("Timeout", $"{HostLabel} did not answer when a terminal was to be opened.");
            throw;
        }
    }

    private string? SignInRefused { get { lock (_linkLock) return _signInRefused; } }

    // ── left for the worker ──

    internal void Kick()
    {
        try { _work.Release(); }
        catch (SemaphoreFullException) { /* it has work to look at already */ }
        catch (ObjectDisposedException) { }
    }

    internal void TookOutput(RemotePtyConnection terminal, long taken)
    {
        if (taken - terminal.Told >= HeardAfterBytes) Kick();
    }

    internal void Forget(RemotePtyConnection terminal)
    {
        if (!_terminals.TryRemove(terminal.Id, out _)) return;
        // One that was lost is not there any more.
        if (terminal.LostBecause is not null) return;
        Volatile.Write(ref _lastEndAt, _clock.GetTimestamp());
        _ends.Enqueue(terminal.Id);
        Kick();
    }

    /// <summary>On the transport's thread, and nothing may come out of it: an exception there breaks the session.</summary>
    private void OnOutput(string id, string record)
    {
        try
        {
            if (_terminals.TryGetValue(id, out var terminal)) terminal.Take(RemoteRecord.Parse(record));
        }
        catch (Exception ex)
        {
            _log($"a record of output could not be read: {ex.GetType().Name}");
        }
    }

    // ── the worker ──

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Volatile.Read(ref _target) is not { } target)
                {
                    await WaitForWorkAsync(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                    continue;
                }
                if (SignInRefused is not null)
                {
                    await _work.WaitAsync(ct).ConfigureAwait(false);
                    continue;
                }
                if (_pickUpAgain || !target.IsOpen)
                {
                    await PickUpAgainAsync(target, ct).ConfigureAwait(false);
                    continue;
                }
                if (!await StepAsync(target, ct).ConfigureAwait(false))
                    await WaitForWorkAsync(HeardEvery, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // The request was not answered. What it was for is still there, and is asked again.
                _log($"a request to {HostLabel} failed: {ex.GetType().Name}");
                SaySilent(null);
                _pickUpAgain = ex is TimeoutException || _failures >= TryAgainAfter.Length;
                try { await PauseAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task WaitForWorkAsync(TimeSpan atMost, CancellationToken ct)
    {
        if (_terminals.IsEmpty) atMost = Timeout.InfiniteTimeSpan;
        await _work.WaitAsync(atMost, ct).ConfigureAwait(false);
    }

    private Task PauseAsync(CancellationToken ct) =>
        Task.Delay(TryAgainAfter[Math.Min(_failures++, TryAgainAfter.Length - 1)], _clock, ct);

    /// <summary>One request, and the answer noted. The session has one place, so nothing here runs beside another.</summary>
    private async Task<T> AskAsync<T>(Func<CancellationToken, Task<T>> request, CancellationToken ct)
    {
        Volatile.Write(ref _askedAt, _clock.GetTimestamp());
        try
        {
            var answer = await request(ct).WaitAsync(GiveUpAfter, _clock, ct).ConfigureAwait(false);
            Answered();
            return answer;
        }
        catch (RemoteTerminalRefusedException)
        {
            Answered(); // a no is an answer
            throw;
        }
        finally
        {
            Volatile.Write(ref _askedAt, 0);
        }
    }

    private Task AskAsync(Func<CancellationToken, Task> request, CancellationToken ct) =>
        AskAsync(async c => { await request(c).ConfigureAwait(false); return true; }, ct);

    /// <summary>One round: every terminal gets one request at most. False when there was nothing to do.</summary>
    private async Task<bool> StepAsync(IRemoteTarget target, CancellationToken ct)
    {
        var did = false;
        while (_ends.TryPeek(out var ended))
        {
            await AskAsync(c => target.ForgetAsync(ended, c), ct).ConfigureAwait(false);
            _ends.TryDequeue(out _);
            did = true;
        }
        while (_openings.TryPeek(out var opening))
        {
            await OpenOneAsync(target, opening, ct).ConfigureAwait(false);
            _openings.TryDequeue(out _);
            did = true;
        }
        foreach (var terminal in _terminals.Values)
        {
            if (!terminal.Started || terminal.NextWork() is not { } work) continue;
            try { did |= await DoAsync(target, terminal, work, ct).ConfigureAwait(false); }
            catch
            {
                terminal.PutBack(work);
                throw;
            }
        }
        return await SayHeardAsync(target, ct).ConfigureAwait(false) || did;
    }

    private async Task OpenOneAsync(IRemoteTarget target, Opening opening, CancellationToken ct)
    {
        if (opening.Done.Task.IsCompleted) return; // given up meanwhile
        try
        {
            await AskAsync(c => target.StartAsync(opening.Terminal.Id, opening.CommandLine, opening.Folder, opening.Cols, opening.Rows, c), ct).ConfigureAwait(false);
            await AskAsync(c => target.SendFromAsync(opening.Terminal.Id, 0, 0, c), ct).ConfigureAwait(false);
            opening.Terminal.Started = true;
            opening.Done.TrySetResult();
        }
        catch (RemoteTerminalRefusedException ex)
        {
            opening.Done.TrySetException(ex);
        }
    }

    /// <returns>False when it did not get further, so that it is not tried again at once.</returns>
    private async Task<bool> DoAsync(IRemoteTarget target, RemotePtyConnection terminal, RemotePtyConnection.Work work, CancellationToken ct)
    {
        switch (work)
        {
            case RemotePtyConnection.Work.End:
                await AskAsync(c => target.KillAsync(terminal.Id, c), ct).ConfigureAwait(false);
                return true;
            case RemotePtyConnection.Work.Size size:
                await AskAsync(c => target.ResizeAsync(terminal.Id, size.Cols, size.Rows, c), ct).ConfigureAwait(false);
                return true;
            case RemotePtyConnection.Work.SendFrom from:
                if (!await AskAsync(c => target.SendFromAsync(terminal.Id, from.Offset, from.Taken, c), ct).ConfigureAwait(false)) terminal.Lose(GoneText);
                return true;
            case RemotePtyConnection.Work.Input input:
                var taken = await AskAsync(c => target.InputAsync(terminal.Id, input.Number, input.Data, c), ct).ConfigureAwait(false);
                if (taken < 0) terminal.Lose(GoneText);
                else if (!terminal.InputTaken(taken))
                {
                    // The program there does not read what is typed. The output goes on meanwhile.
                    await Task.Delay(TimeSpan.FromMilliseconds(100), _clock, ct).ConfigureAwait(false);
                    return false;
                }
                return true;
            default:
                return false;
        }
    }

    private async Task<bool> SayHeardAsync(IRemoteTarget target, CancellationToken ct)
    {
        var there = _terminals.Values.Where(t => t.Started && !t.IsOver).Select(t => (Terminal: t, t.Taken)).ToList();
        if (there.Count == 0) return false;
        if (_clock.GetElapsedTime(_heardAt) < HeardEvery && !there.Any(t => t.Taken - t.Terminal.Told >= HeardAfterBytes)) return false;
        var unknown = await AskAsync(c => target.HeardAsync([.. there.Select(t => (t.Terminal.Id, t.Taken))], c), ct).ConfigureAwait(false);
        _heardAt = _clock.GetTimestamp();
        foreach (var (terminal, taken) in there)
        {
            terminal.Told = taken;
            if (unknown.Contains(terminal.Id)) terminal.Lose(GoneText);
        }
        return true;
    }

    private string GoneText =>
        $"{HostLabel} no longer has this terminal: the connection was away too long, or {HostLabel} was restarted.";

    private async Task PickUpAgainAsync(IRemoteTarget target, CancellationToken ct)
    {
        SaySilent(null);
        bool same;
        int signInNo;
        lock (_linkLock) signInNo = _signInNo;
        // A step of it that is never answered must not hold up the next try.
        using var limit = new CancellationTokenSource(GiveUpAfter, _clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            same = await target.ReattachAsync(either.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log($"{HostLabel} could not be reached again: {ex.GetType().Name}");
            TaskCompletionSource? waiting;
            lock (_linkLock)
            {
                if (ex is PsRemoteException { Reason: PsRemoteFailure.AuthFailed } && signInNo == _signInNo) _signInRefused = ex.Message;
                (waiting, _pickedUp) = (_pickedUp, null);
            }
            // Composed for people (PsRemoteException): a changed password is worth knowing. After the lines above: it says whether
            // the sign-in was refused.
            SaySilent((ex as PsRemoteException)?.Message);
            _pickUpAgain = true;
            waiting?.TrySetException(ex as PsRemoteException ?? (Exception)new RemoteTerminalRefusedException("Unreachable", $"{HostLabel} does not answer."));
            if (SignInRefused is null) await PauseAsync(ct).ConfigureAwait(false);
            return;
        }
        _pickUpAgain = false;
        if (same)
        {
            _log($"the session on {HostLabel} is there again");
            // What was sent meanwhile is lost; each terminal goes on from the last byte it has.
            foreach (var terminal in _terminals.Values) terminal.AskAgain();
            _heardAt = 0;
            SayPickedUp();
            return;
        }
        _log($"{HostLabel} no longer has the session");
        await _connecting.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _target, null);
            _info = null;
        }
        finally
        {
            _connecting.Release();
        }
        _ends.Clear();
        while (_openings.TryDequeue(out var opening)) opening.Done.TrySetException(new RemoteTerminalRefusedException("Lost", GoneText));
        foreach (var terminal in _terminals.Values) terminal.Lose(GoneText);
        Answered();
        await target.DisposeAsync().ConfigureAwait(false);
        SayPickedUp(); // who waits for it then opens a new session
    }

    private void SayPickedUp()
    {
        TaskCompletionSource? waiting;
        lock (_linkLock) (waiting, _pickedUp) = (_pickedUp, null);
        waiting?.TrySetResult();
    }

    // ── whether it answers ──

    private void LookForSilence()
    {
        var asked = Volatile.Read(ref _askedAt);
        if (asked != 0 && _clock.GetElapsedTime(asked) >= SilentAfter) SaySilent(null);
    }

    private void Answered()
    {
        _failures = 0;
        SetLink(_ => default);
    }

    /// <summary>A refused sign-in is not tried again until the user connects again: the window must not promise it.</summary>
    private void SaySilent(string? because) =>
        SetLink(now => new RemoteLink(now.SilentSince ?? _clock.GetUtcNow(), because ?? now.Because, _signInRefused is not null));

    private void SetLink(Func<RemoteLink, RemoteLink> change)
    {
        lock (_linkLock)
        {
            var next = change(_link);
            if (next == _link) return;
            _link = next;
        }
        foreach (var terminal in _terminals.Values) terminal.SayState();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _silenceWatch.DisposeAsync().ConfigureAwait(false);
        try { await _worker.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException) { /* a request that is not answered */ }
        if (Interlocked.Exchange(ref _target, null) is { } target) await target.DisposeAsync().ConfigureAwait(false);
    }
}
