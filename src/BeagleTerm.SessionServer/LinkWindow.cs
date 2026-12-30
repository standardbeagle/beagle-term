namespace BeagleTerm.SessionServer;

/// <summary>
/// How much may be on its way to a window at once, measured from what the window says it has received: what the link carries in one
/// round trip, and <see cref="Queue"/> more, so that the link stays busy and a typed letter's echo waits behind no more than that.
/// More on its way would only stand in a buffer in front of the echo (docs/design/typing-latency.md).
///
/// <para>As in BBR: the rate is the best of the last round trips, the delay the shortest of the last seconds. It begins by doubling until the
/// rate stops growing or a queue stands. After that, a full round trip in which no queue stood shows that the link carries more, and the
/// next may have <see cref="More"/> times as much. Because the queue it allows would in time count as delay, it lets the queue run empty
/// once in <see cref="DelayFor"/>. Not thread-safe: its owner's lock guards it.</para>
/// </summary>
internal sealed class LinkWindow(TimeProvider clock)
{
    internal static readonly TimeSpan Queue = TimeSpan.FromMilliseconds(15);
    internal static readonly TimeSpan DelayFor = TimeSpan.FromSeconds(10);
    /// <summary>Always allowed: two lines of a busy terminal.</summary>
    internal const long Least = 16 * 1024;
    private const int RateRounds = 10;
    private const double More = 1.25;

    private readonly record struct Sent(long Through, long At, long ReceivedThen, long ReceivedAt, long ReceivedWasSentAt, bool LinkWasFull);

    private readonly Queue<Sent> _onItsWay = new();
    private readonly double[] _rates = new double[RateRounds]; // bytes a second, the best of each round
    private long _sent, _received, _receivedAt = clock.GetTimestamp();
    /// <summary>When the last line that arrived had been sent.</summary>
    private long _receivedWasSentAt = clock.GetTimestamp();
    private long _round, _roundEndsAt;
    private double _delay = double.PositiveInfinity; // seconds
    private long _delayAt;
    private bool _starting = true, _wasFull, _roundWasFull, _carriesMore;
    /// <summary>
    /// The look at the delay without a queue. <c>Emptying</c>: what stands in the queue is still arriving, and says nothing about it.
    /// <c>Empty</c>: a round trip without one. <c>Refilling</c>: the next, which began half full and so says nothing about room.
    /// </summary>
    private enum Look { None, Emptying, Empty, Refilling }
    private Look _look;
    /// <summary>The best rate of the last round that had one. The link may have become slower than <see cref="_rates"/> know.</summary>
    private double _lastRate = double.PositiveInfinity;
    private double _grownTo;
    /// <summary>The shortest delay of this round: longer than the shortest of all, a queue stands.</summary>
    private double _roundDelay = double.PositiveInfinity;
    private int _roundsWithoutGrowth;

    internal long OnItsWay => _sent - _received;

    internal bool HasRoom
    {
        get
        {
            var room = OnItsWay < Size;
            if (!room) _wasFull = true;
            return room;
        }
    }

    internal long Size
    {
        get
        {
            var rate = _rates.Max();
            if (rate <= 0) return Least * 2;
            if (_look is Look.Emptying or Look.Empty) return Math.Max(Least / 4, (long)(Math.Min(rate, _lastRate) * _delay / 2));
            return Math.Max(Least, (long)(rate * ((_starting ? 2 : _carriesMore ? More : 1) * _delay + Queue.TotalSeconds)));
        }
    }

    internal void Send(int bytes)
    {
        var now = clock.GetTimestamp();
        if (OnItsWay == 0) _receivedAt = _receivedWasSentAt = now; // a pause is no slow link
        _sent += bytes;
        _onItsWay.Enqueue(new(_sent, now, _received, _receivedAt, _receivedWasSentAt, _wasFull));
        _roundWasFull |= _wasFull;
        _wasFull = false;
    }

    /// <summary>The window has received this much more. What it cannot have received does not count.</summary>
    internal void ReceivedMore(long bytes)
    {
        var through = Math.Min(_sent, _received + bytes);
        if (through <= _received) return;
        var now = clock.GetTimestamp();
        Sent last = default;
        while (_onItsWay.TryPeek(out var first) && first.Through <= through) last = _onItsWay.Dequeue();
        _received = through;
        _receivedAt = now;
        if (_look == Look.Emptying && OnItsWay <= Size) (_look, _roundEndsAt) = (Look.Empty, _sent);
        if (last.Through == 0) return; // a part of a line
        _receivedWasSentAt = last.At;

        var delay = clock.GetElapsedTime(last.At, now).TotalSeconds;
        if (delay <= _delay || (_look == Look.Empty && last.ReceivedThen >= _roundEndsAt))
        {
            _delay = Math.Max(delay, 0.0001);
            _delayAt = now;
        }

        if (last.ReceivedThen >= _roundEndsAt && _look != Look.Emptying) EndRound(now);
        _roundDelay = Math.Min(_roundDelay, delay);
        // What a lost packet held back arrives all at once. It was not carried faster than it was sent, so the longer time counts.
        var over = Math.Max(clock.GetElapsedTime(last.ReceivedAt, now).TotalSeconds,
            clock.GetElapsedTime(last.ReceivedWasSentAt, last.At).TotalSeconds);
        var rate = (through - last.ReceivedThen) / Math.Max(over, 0.0001);
        // Little to send says nothing about the link, unless it was carried faster than thought.
        if (last.LinkWasFull || rate > _rates.Max()) _rates[_round % RateRounds] = Math.Max(_rates[_round % RateRounds], rate);
    }

    private void EndRound(long now)
    {
        var best = _rates.Max();
        // A queue is one also when all there is to send is on its way.
        if (!double.IsPositiveInfinity(_roundDelay) && _roundDelay > _delay + Queue.TotalSeconds) _starting = false;
        // But little to send says nothing about what the link carries.
        else if (_starting && _roundWasFull)
        {
            if (best > _grownTo * 1.25) (_grownTo, _roundsWithoutGrowth) = (best, 0);
            else if (++_roundsWithoutGrowth >= 3) _starting = false;
        }
        if (_rates[_round % RateRounds] is > 0 and var last) _lastRate = last;
        _carriesMore = _roundWasFull && _look == Look.None && _roundDelay < _delay + Queue.TotalSeconds / 2;
        _roundWasFull = false;
        _look = _look == Look.Empty ? Look.Refilling : clock.GetElapsedTime(_delayAt, now) > DelayFor ? Look.Emptying : Look.None;
        _roundEndsAt = _sent;
        _roundDelay = double.PositiveInfinity;
        // A round in which the link was never full keeps the rate that is known.
        if (_rates[_round % RateRounds] > 0) _rates[++_round % RateRounds] = 0;
    }
}
