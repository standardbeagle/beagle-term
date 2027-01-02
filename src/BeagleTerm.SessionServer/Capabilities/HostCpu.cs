namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>What this host's processor said at one look.</summary>
/// <param name="Pressure">The share of the last five minutes, in per cent, in which something waited for a core. Null: the host does not say (not Linux).</param>
/// <param name="FreeCores">Cores nobody used since the look before. Null: not measured.</param>
internal sealed record HostCpuReading(double? Pressure, double? FreeCores, int Cores);

/// <summary>
/// How busy this host's processor is, for who asks again and again: measured between two looks instead of over a wait of its own
/// (<see cref="HostResourceMeter"/>), and taken anew at most every <see cref="LookEvery"/>, which is also what smooths it.
/// </summary>
internal sealed class HostCpu(TimeProvider? time = null)
{
    internal static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private HostResourceMeter.CpuSample? _last = HostResourceMeter.CpuTimes();
    private long _lookedAt;
    private HostCpuReading? _reading;

    public HostCpuReading Read()
    {
        lock (_gate)
        {
            if (_reading is { } known && _time.GetElapsedTime(_lookedAt) < LookEvery) return known;
            var (before, now, cores) = (_last, HostResourceMeter.CpuTimes(), Environment.ProcessorCount);
            (_last, _lookedAt) = (now, _time.GetTimestamp());
            return _reading = new(HostLoadSignals.CpuPressure(), HostResourceMeter.BusyCores(before, now, cores) is { } busy ? cores - busy : null, cores);
        }
    }
}
