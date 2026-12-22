namespace BeagleTerm.Motion;

/// <summary>
/// The ONE place the window's motion tier is decided, from the host's facts about the machine and the page's two
/// (the user's setting, <c>prefers-reduced-motion</c>). Each window's router owns one, since each window has its own
/// page facts; the machine's facts are the same for all.
///
/// <para>
/// Why tiers at all: anything that moves makes Chromium produce frames, and in WebView2 each frame is work for the
/// renderer AND the GPU process. On battery, in power saver, on a busy or hot machine, or across a remote desktop
/// (every frame goes down the wire), the same ring that is fine on a plugged-in laptop is a cost the user did not ask
/// for. Calm keeps every state's colour and stops the motion; static drops animation entirely and lets shape say it.
/// </para>
///
/// <para>The rules, most restrictive wins:</para>
/// <list type="number">
/// <item>The user's setting first: Always is full, Never is static, whatever the machine says.</item>
/// <item>Reduced motion (the OS "show animations" off, or the page's <c>prefers-reduced-motion</c>) → static.</item>
/// <item>Power saver (Windows Energy/Battery Saver, macOS Low Power Mode, Linux <c>power-saver</c>) → static.</item>
/// <item>On battery → calm; at or under <see cref="BatteryLowPercent"/> → static. Back to full only after
/// <see cref="AcReturnHold"/> on AC.</item>
/// <item>Busy: CPU at or over <see cref="CpuStaticPercent"/> for <see cref="CpuSustain"/>, or Linux PSI <c>cpu some
/// avg10</c> at or over <see cref="PressureStaticPercent"/> → static; CPU at or over <see cref="CpuCalmPercent"/> for
/// <see cref="CpuSustain"/> → calm. A busy tier is left only after <see cref="CpuLeaveAfter"/> below the lower line
/// (under <see cref="CpuCalmPercent"/> to leave static for calm, under <see cref="CpuQuietPercent"/> to reach full) —
/// the gap is the hysteresis that stops it flapping.</item>
/// <item>Thermal serious or critical → static, held <see cref="ThermalHold"/> after it clears.</item>
/// <item>A remote desktop session → calm.</item>
/// <item>The tier changes at most once per <see cref="MinChangeInterval"/>, except toward static, which is at once, and
/// except for the user's own choice: Always or Never, or going back to Auto, applies at once. The interval is for
/// machine facts near a line, never for a setting the user just changed.</item>
/// </list>
/// </summary>
internal sealed class MotionTierDecider
{
    internal const int BatteryLowPercent = 30;
    internal static readonly TimeSpan AcReturnHold = TimeSpan.FromMinutes(2);
    internal const double CpuStaticPercent = 80;
    internal const double CpuCalmPercent = 60;
    internal const double CpuQuietPercent = 40;
    internal const double PressureStaticPercent = 40;
    internal static readonly TimeSpan CpuSustain = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan CpuLeaveAfter = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan ThermalHold = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan MinChangeInterval = TimeSpan.FromSeconds(30);

    private MotionTier _tier = MotionTier.Full;
    private DateTime? _lastChangeAt;
    private MotionPreference? _lastPreference;
    private DateTime? _lastOnBatteryAt;
    private DateTime? _thermalHotUntil;

    // The busy rule's own tier and the moments each line was crossed (null while on the other side of it).
    private MotionTier _cpuTier = MotionTier.Full;
    private DateTime? _over80Since, _over60Since, _under60Since, _under40Since;

    /// <summary>The tier decided last, and why (the rules that held it there; empty for full).</summary>
    public MotionTier Tier => _tier;
    public IReadOnlyList<string> Reasons { get; private set; } = [];

    /// <summary>One decision from the facts as they are now. Call it on every sample: the busy rule counts time.</summary>
    public MotionTier Decide(MotionFacts machine, MotionPageFacts page, DateTime now)
    {
        var reasons = new List<string>();
        var want = Wanted(machine, page, now, reasons);
        var userChose = _lastPreference is { } before && before != page.Preference;
        _lastPreference = page.Preference;
        var changeAllowed = want == MotionTier.Static
            || userChose
            || page.Preference != MotionPreference.Auto
            || _lastChangeAt is not { } last
            || now - last >= MinChangeInterval;
        if (want != _tier && changeAllowed)
        {
            _tier = want;
            _lastChangeAt = now;
        }
        Reasons = _tier == want ? reasons : [.. reasons, "settling"];
        return _tier;
    }

    private MotionTier Wanted(MotionFacts f, MotionPageFacts page, DateTime now, List<string> reasons)
    {
        // The busy rule keeps time whatever else decides, so it is current when the other reasons go.
        var cpu = BusyTier(f, now);
        TrackBattery(f, now);
        var thermalHot = f.Thermal is ThermalLevel.Serious or ThermalLevel.Critical;
        if (thermalHot) _thermalHotUntil = now + ThermalHold;

        switch (page.Preference)
        {
            case MotionPreference.Always:
                reasons.Add("always animate");
                return MotionTier.Full;
            case MotionPreference.Never:
                reasons.Add("never animate");
                return MotionTier.Static;
        }

        var tier = MotionTier.Full;
        void Add(MotionTier t, string why)
        {
            reasons.Add(why);
            if (t > tier) tier = t;
        }

        if (page.ReducedMotion || f.OsAnimationsOff == true) Add(MotionTier.Static, "reduced motion");
        if (f.PowerSaver == true) Add(MotionTier.Static, "power saver");
        if (f.OnBattery == true)
        {
            if (f.BatteryPercent is { } pct && pct <= BatteryLowPercent) Add(MotionTier.Static, $"battery {pct}%");
            else Add(MotionTier.Calm, "on battery");
        }
        else if (_lastOnBatteryAt is { } off && now - off < AcReturnHold)
            Add(MotionTier.Calm, "just plugged in");
        if (cpu == MotionTier.Static) Add(MotionTier.Static, "machine busy");
        else if (cpu == MotionTier.Calm) Add(MotionTier.Calm, "machine getting busy");
        if (thermalHot) Add(MotionTier.Static, "machine hot");
        else if (_thermalHotUntil is { } until && now < until) Add(MotionTier.Static, "machine cooling down");
        if (f.RemoteSession == true) Add(MotionTier.Calm, "remote desktop");
        return tier;
    }

    private void TrackBattery(MotionFacts f, DateTime now)
    {
        if (f.OnBattery == true) _lastOnBatteryAt = now;
    }

    private MotionTier BusyTier(MotionFacts f, DateTime now)
    {
        if (f.CpuPercent is not { } cpu)
        {
            // No reading: what the pressure alone says, else hold where it was (a missed sample is not "quiet").
            if (f.CpuPressure is { } p0 && p0 >= PressureStaticPercent) _cpuTier = MotionTier.Static;
            return _cpuTier;
        }
        static void Line(bool over, ref DateTime? since, DateTime now)
        {
            if (over) since ??= now;
            else since = null;
        }
        Line(cpu >= CpuStaticPercent, ref _over80Since, now);
        Line(cpu >= CpuCalmPercent, ref _over60Since, now);
        Line(cpu < CpuCalmPercent, ref _under60Since, now);
        Line(cpu < CpuQuietPercent, ref _under40Since, now);
        bool Held(DateTime? since, TimeSpan span) => since is { } s && now - s >= span;

        var pressured = f.CpuPressure is { } p && p >= PressureStaticPercent;
        var toStatic = pressured || Held(_over80Since, CpuSustain);
        var toCalm = Held(_over60Since, CpuSustain);
        var quiet = !pressured && Held(_under40Since, CpuLeaveAfter);
        var easing = !pressured && Held(_under60Since, CpuLeaveAfter);
        _cpuTier = _cpuTier switch
        {
            MotionTier.Full => toStatic ? MotionTier.Static : toCalm ? MotionTier.Calm : MotionTier.Full,
            MotionTier.Calm => toStatic ? MotionTier.Static : quiet ? MotionTier.Full : MotionTier.Calm,
            _ => toStatic ? MotionTier.Static : quiet ? MotionTier.Full : easing ? MotionTier.Calm : MotionTier.Static,
        };
        return _cpuTier;
    }
}
