using System.Diagnostics;
using System.Text;
using BeagleTerm.SessionServer.Mosh;
using BeagleTerm.Tests.Mosh;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/mosh-connection.kdl: the real <see cref="MoshPtyConnection"/> on a test clock, over a UDP socket on 127.0.0.1, against
/// a host that keeps to the protocol (<see cref="LoopbackMoshHost"/>). The driver is the network and the program there.
/// Everything the terminal does by itself (falling silent, asking again, giving up) comes from moving the clock.
/// </summary>
sealed class MoshConnectionDriver : IScenarioDriver
{
    public const string Fixture = "mosh-terminal";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(15);

    /// <summary>For something not to happen in: the terminal's loop looks at the clock four times in a real second, or more often.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);
    private const string Text = "ls -l\r";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly LoopbackMoshHost _host = new() { Away = true };
    private readonly CancellationTokenSource _stop = new();
    private Task<MoshPtyConnection?> _opening = null!;
    private MoshPtyConnection? _terminal;
    private bool _answers, _away, _left, _typed;

    public Task<Reply?> StartAsync()
    {
        _opening = MoshPtyConnection.OpenAsync("devbox", _host.Start(), 80, 24, AnswerWithin, _stop.Token, _time);
        return Task.FromResult<Reply?>(null);
    }

    /// <summary>Until its first answer the host is only away: what it was sent is said again, so nothing tells the two apart.</summary>
    private void SetNetwork(bool away)
    {
        _away = away;
        _host.Away = away || !_answers;
    }

    private async Task<bool> PassUntilAsync(Func<bool> done, TimeSpan? step = null)
    {
        var from = Stopwatch.StartNew();
        while (!done())
        {
            if (from.Elapsed > Bound) return false;
            _time.Advance(step ?? TimeSpan.FromMilliseconds(200));
            await Task.Delay(20);
        }
        return true;
    }

    private static Reply Said(bool so, string otherwise) => so ? Reply.Done() : Reply.Fault(otherwise);

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "answer":
                _answers = true;
                SetNetwork(away: false);
                if (!await PassUntilAsync(() => _opening.IsCompleted)) return Reply.Fault("the terminal never took the first answer");
                _terminal = await _opening;
                return Said(_terminal is not null, "the terminal gave up although the host answered");
            case "giveUp":
                return Said(await PassUntilAsync(() => _opening.IsCompleted, TimeSpan.FromSeconds(1)), "the terminal waits for a first answer for ever");
            case "fallSilent":
                _time.Advance(MoshPtyConnection.SilentAfter + TimeSpan.FromSeconds(1));
                await Task.Delay(Settle);
                _time.Advance(TimeSpan.FromHours(9)); // a night asleep
                await Task.Delay(Settle);
                return Reply.Done();
            case "lose":
                SetNetwork(away: true);
                return Reply.Done();
            case "comeBack" or "comeBackToAnEnd":
                var heard = _host.Heard;
                SetNetwork(away: false);
                if (_terminal is not { } waiting) return Reply.Done();
                return Said(await PassUntilAsync(() => r.Action == "comeBackToAnEnd" ? waiting.HasEnded
                    : _host.Heard > heard && !Silent && (!_typed || _host.Typed.Length > 0)), "the terminal did not go on when the host could be heard again");
            case "exit":
                _host.EndProgram();
                return Said(await PassUntilAsync(() => _terminal!.HasEnded), "the terminal goes on after its program");
            case "exitUnheard":
                _host.EndProgram();
                await Task.Delay(Settle);
                return Reply.Done();
            case "close" or "closeUnheard":
                _left = true;
                _terminal!.Dispose();
                return Said(await PassUntilAsync(() => _terminal.HasEnded), "the terminal goes on after it was closed");
            case "type" or "typeUnheard":
                _typed = true;
                await _terminal!.WriterStream.WriteAsync(Encoding.UTF8.GetBytes(Text));
                if (r.Action == "type") return Said(await PassUntilAsync(() => _host.Typed.Length > 0), "what was typed did not arrive");
                await Task.Delay(Settle);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private bool Silent => _terminal!.State!["link"]!.GetValue<string>() == "silent";

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Terminal" => Reply.Ok(!_opening.IsCompleted ? "Starting" : _opening.Result is null ? "NoAnswer"
            : _terminal!.HasEnded ? "Ended" : Silent ? "Silent" : "Up"),
        "Network" => Reply.Ok(_away ? "Away" : "Through"),
        "Program" => Reply.Ok(_host.Ended ? "Gone" : "Running"),
        "User" => Reply.Ok(_left ? "Left" : "Here"),
        "Typing" => _host.Typed switch
        {
            Text => Reply.Ok("Arrived"),
            "" => Reply.Ok(_typed ? "Waiting" : "Nothing"),
            var other => Reply.Fault($"the program got {other.Length} characters instead of {Text.Length}"),
        },
        _ => Reply.Fault($"no machine {machine}"),
    });

    public void Dispose()
    {
        _stop.Cancel();
        _terminal?.Dispose();
        _host.Dispose();
    }
}
