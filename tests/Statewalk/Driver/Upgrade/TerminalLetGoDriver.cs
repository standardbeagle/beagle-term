using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/terminal-let-go.kdl: a real session server with a program that keeps what is typed, and a real hand-over of it
/// (<see cref="HandoverHost"/>). Each key is a <c>process.input</c> over the wire on a connection of its own to the old server, since one
/// connection's keys stand behind one another. Linux only.
///
/// Pause points: upgrade.serving-heard = the old server has the word of the new one, and has not begun to let go;
/// upgrade.forgetting = <c>HandoverGate.LetGoAsync</c> is done, and the terminals are forgotten next; handover.admitted = the gate has
/// let a key in, and its handler has not looked for the terminal.
/// Bindings: serve = <c>UpgradeAsync</c> up to the first of these, the new server complete; letGo and forget = the old one goes on; type
/// = a key held at the third; write = that key goes on; typeMeanwhile and typeAfter = a key that nothing holds.
/// Observed: whether the old server has the terminal, and where its hand-over is; of a key, its reply and what the program has. A hand-over
/// about to forget the terminals while a key is held is reported as such: the gate should not have let it get there.
/// </summary>
sealed class TerminalLetGoDriver : IScenarioDriver
{
    public const string Fixture = "old-daemon-with-a-window";
    private const string Donor = "donor", Heard = "upgrade.serving-heard", Forgetting = "upgrade.forgetting", Admitted = "handover.admitted";

    private readonly string _file;
    private readonly HandoverHost _host = new();
    private readonly SeamControl _seams = new();
    private readonly Dictionary<string, (DaemonWireClient Window, int Id)> _keys = new(StringComparer.Ordinal);
    private string _terminal = "";
    private bool _lettingGo;

    public TerminalLetGoDriver(string directory)
    {
        _file = Path.Combine(Directory.CreateDirectory(directory).FullName, "typed");
        // The scenario decides when a key is written, not the time it takes.
        _host.Old.LetGoTimeoutForTests = HandoverHost.Bound;
    }

    public async Task<Reply?> StartAsync()
    {
        if (!OperatingSystem.IsLinux()) return Reply.Unsupported("a terminal moves by its descriptor on Linux only");
        await _host.Old.StartAsync();
        var window = await _host.ConnectAsync(_host.Old, window: true);
        _terminal = await _host.SpawnAsync(window, "bash", ["--norc", "--noprofile", "-c", $"stty -echo; exec cat > '{_file}'"]);
        // Held by one of them, it would refuse the other's keys.
        HandoverHost.Result(await window.RequestAsync("process.detach", new { processId = _terminal }, HandoverHost.Bound), "process.detach");
        await UntilAsync(() => File.Exists(_file), "the program did not start", HandoverHost.Bound);
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "serve":
            {
                _seams.Arm(Donor, Heard, Forgetting);
                SeamControl.Actor = Donor;
                if (await _host.BindAsync() is not { } launch)
                {
                    var outcome = await _host.Outcome!;
                    return Reply.Refused(outcome.Stage ?? "failed", outcome.Reason);
                }
                await launch.CompleteAsync(_host.New!);
                return await _seams.UntilParkedAsync(Donor, Heard) ? Reply.Done() : Reply.Refused("not-heard", "the old server did not hear that the new one serves");
            }
            case "letGo":
                if (!_seams.Go(Donor)) return Reply.Fault("no hand-over was under way");
                _lettingGo = true;
                // With a key being written it waits for that; otherwise it stops just before it forgets the terminals.
                await _seams.SettleAsync(Donor, _host.Outcome!);
                return Reply.Done();
            case "forget":
                if (!_host.Old.HandedOver || _seams.ParkedAt(Donor) == Heard) return Reply.Refused("not-letting-go", "the old server has not begun to let go");
                if (_host.Outcome!.IsCompleted) return Reply.Refused("forgotten", "it has forgotten them");
                if (_seams.ParkedAt(Donor) != Forgetting && await _seams.SettleAsync(Donor, _host.Outcome!) != Forgetting)
                    return Reply.Refused("still-writing", "a key is still being written");
                _seams.Go(Donor);
                var ended = await _host.Outcome!.WaitAsync(HandoverHost.Bound);
                if (!ended.Upgraded) return Reply.Refused(ended.Stage ?? "failed", ended.Reason);
                // What waited is sent on now. One that never gets an answer is seen as waiting still.
                foreach (var key in _keys.Keys.Where(k => _seams.ParkedAt(k) is null)) await AnsweredAsync(key);
                return Reply.Done();
            case "type":
                await SendAsync(r.Instance!, held: true);
                return await _seams.UntilParkedAsync(r.Instance!, Admitted) ? Reply.Done() : Reply.Refused("not-let-in", "the gate did not let the key in");
            case "typeMeanwhile":
                await SendAsync(r.Instance!, held: false);
                await Task.WhenAny(_keys[r.Instance!].Window.AwaitReplyAsync(_keys[r.Instance!].Id, HandoverHost.Bound), Task.Delay(SeamControl.Settle));
                return Reply.Done();
            case "typeAfter":
                await SendAsync(r.Instance!, held: false);
                await AnsweredAsync(r.Instance!);
                return Reply.Done();
            case "write" or "writeLate":
                if (!_seams.Go(r.Instance!)) return Reply.Fault($"key {r.Instance} was not under way");
                await AnsweredAsync(r.Instance!);
                // The hand-over waited for this one, unless another is still being written.
                if (_lettingGo && !_keys.Keys.Any(k => _seams.ParkedAt(k) is not null)) await _seams.ParkedOrEndedAsync(Donor, _host.Outcome!);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task SendAsync(string key, bool held)
    {
        // What the server does for a connection runs under the name it was made under.
        SeamControl.Actor = key;
        var window = await _host.ConnectAsync(_host.Old, window: true);
        SeamControl.Actor = null;
        if (held) _seams.Arm(key, Admitted);
        _keys[key] = (window, window.Send("process.input",
            new { processId = _terminal, data = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(key + "\n")) }));
    }

    /// <summary>The key has its reply, and when that says it was typed, the program has read it. Where either never comes, what is observed says so.</summary>
    private async Task AnsweredAsync(string key)
    {
        try
        {
            var reply = await _keys[key].Window.AwaitReplyAsync(_keys[key].Id, HandoverHost.Answer);
            if (HandoverHost.Reason(reply) is null) await UntilAsync(() => Has(key) > 0, $"the program did not get key {key}", HandoverHost.Answer);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException) { }
    }

    private int Has(string key) => File.ReadAllLines(_file).Count(line => line == key);

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine == "Key" ? KeyNow(instance) : TerminalsNow()));

    private string TerminalsNow()
    {
        if (!HandoverHost.Has(_host.Old, _terminal)) return HandoverHost.Has(_host.New, _terminal) ? "Forgotten" : "Lost";
        if (!_host.Old.HandedOver) return "Ours";
        if (_seams.ParkedAt(Donor) == Heard) return "Theirs";
        return _seams.ParkedAt(Donor) == Forgetting && _keys.Keys.Any(k => _seams.ParkedAt(k) is not null) ? "ForgettingUnderAKey" : "LettingGo";
    }

    private string KeyNow(string key)
    {
        if (!_keys.TryGetValue(key, out var sent)) return "Unsent";
        if (_seams.ParkedAt(key) is not null) return "Writing";
        if (sent.Window.TryFindReply(sent.Id) is not { } reply) return Has(key) == 0 ? "Waiting" : "TypedUnanswered";
        return (HandoverHost.Reason(reply), Has(key)) switch
        {
            (null, 1) => "Typed",
            (not null, 0) => "Refused",
            var (no, times) => $"Mixed(refused: {no ?? "no"}, typed {times} times)",
        };
    }

    private static async Task UntilAsync(Func<bool> holds, string otherwise, TimeSpan bound)
    {
        for (var until = DateTime.UtcNow + bound; !holds(); await Task.Delay(1))
            if (DateTime.UtcNow > until) throw new TimeoutException(otherwise);
    }

    public void Dispose()
    {
        SeamControl.Actor = null;
        _seams.Dispose();
        _host.Dispose();
        try { Directory.Delete(Path.GetDirectoryName(_file)!, recursive: true); } catch (IOException) { }
    }
}
