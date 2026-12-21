using BeagleTerm.Motion;
using Xunit;

namespace BeagleTerm.Tests.Motion;

/// <summary>
/// The window's motion tier (<see cref="MotionTierDecider"/>): one case per input, and the hysteresis that keeps a
/// machine near a line from flapping between tiers. On a hand-advanced clock; nothing waits.
/// </summary>
public class MotionTierDeciderTests
{
    private static readonly DateTime T0 = new(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc);
    private static readonly MotionPageFacts Auto = new();
    private static readonly MotionFacts Plugged = new(OnBattery: false, CpuPercent: 5);

    private static MotionTier Once(MotionFacts f, MotionPageFacts? page = null) =>
        new MotionTierDecider().Decide(f, page ?? Auto, T0);

    [Fact]
    public void APluggedInQuietMachine_IsFull() => Assert.Equal(MotionTier.Full, Once(Plugged));

    [Fact]
    public void NothingKnown_IsFull_UnknownIsNeverTheBadCase() => Assert.Equal(MotionTier.Full, Once(MotionFacts.None));

    [Fact]
    public void OnBattery_IsCalm() => Assert.Equal(MotionTier.Calm, Once(new MotionFacts(OnBattery: true, BatteryPercent: 80)));

    [Theory]
    [InlineData(30)]
    [InlineData(12)]
    public void ALowBattery_IsStatic(int percent) =>
        Assert.Equal(MotionTier.Static, Once(new MotionFacts(OnBattery: true, BatteryPercent: percent)));

    [Fact]
    public void ALowReadingOnAC_IsNotLow() => Assert.Equal(MotionTier.Full, Once(new MotionFacts(OnBattery: false, BatteryPercent: 10)));

    [Fact]
    public void PowerSaver_IsStatic() => Assert.Equal(MotionTier.Static, Once(Plugged with { PowerSaver = true }));

    [Fact]
    public void TheOsAnimationSettingOff_IsStatic() => Assert.Equal(MotionTier.Static, Once(Plugged with { OsAnimationsOff = true }));

    [Fact]
    public void ThePagesReducedMotion_IsStatic() => Assert.Equal(MotionTier.Static, Once(Plugged, new MotionPageFacts(ReducedMotion: true)));

    [Fact]
    public void ARemoteDesktop_IsCalm() => Assert.Equal(MotionTier.Calm, Once(Plugged with { RemoteSession = true }));

    [Theory]
    [InlineData((int)ThermalLevel.Serious)]
    [InlineData((int)ThermalLevel.Critical)]
    public void AHotMachine_IsStatic(int level) => Assert.Equal(MotionTier.Static, Once(Plugged with { Thermal = (ThermalLevel)level }));

    [Fact]
    public void AFairThermalState_IsFull() => Assert.Equal(MotionTier.Full, Once(Plugged with { Thermal = ThermalLevel.Fair }));

    [Fact]
    public void LinuxCpuPressure_IsStaticAtOnce() => Assert.Equal(MotionTier.Static, Once(Plugged with { CpuPressure = 45 }));

    [Fact]
    public void TheUsersNever_IsStatic_OnTheBestMachine() =>
        Assert.Equal(MotionTier.Static, Once(Plugged, new MotionPageFacts(MotionPreference.Never)));

    [Fact]
    public void TheUsersAlways_IsFull_WhateverTheMachineSays()
    {
        var worst = new MotionFacts(OnBattery: true, BatteryPercent: 5, PowerSaver: true, CpuPercent: 99, Thermal: ThermalLevel.Critical,
            RemoteSession: true, OsAnimationsOff: true);
        Assert.Equal(MotionTier.Full, Once(worst, new MotionPageFacts(MotionPreference.Always, ReducedMotion: true)));
    }

    [Fact]
    public void TheMostRestrictiveRuleWins_AndEveryReasonIsSaid()
    {
        var d = new MotionTierDecider();
        Assert.Equal(MotionTier.Static, d.Decide(new MotionFacts(OnBattery: true, BatteryPercent: 80, RemoteSession: true, PowerSaver: true), Auto, T0));
        Assert.Equal(["power saver", "on battery", "remote desktop"], d.Reasons);
    }

    [Fact]
    public void BusyCpu_ForTenSeconds_IsStatic_NotBeforeIt()
    {
        var d = new MotionTierDecider();
        var hot = Plugged with { CpuPercent = 90 };
        Assert.Equal(MotionTier.Full, d.Decide(hot, Auto, T0));
        Assert.Equal(MotionTier.Full, d.Decide(hot, Auto, T0.AddSeconds(9)));
        Assert.Equal(MotionTier.Static, d.Decide(hot, Auto, T0.AddSeconds(10)));
    }

    [Fact]
    public void GettingBusy_ForTenSeconds_IsCalm()
    {
        var d = new MotionTierDecider();
        var warm = Plugged with { CpuPercent = 65 };
        d.Decide(warm, Auto, T0);
        Assert.Equal(MotionTier.Calm, d.Decide(warm, Auto, T0.AddSeconds(10)));
    }

    [Fact]
    public void ASpikeUnderTenSeconds_ChangesNothing()
    {
        var d = new MotionTierDecider();
        for (var s = 0; s < 60; s += 5)
            Assert.Equal(MotionTier.Full, d.Decide(Plugged with { CpuPercent = s % 10 == 0 ? 95 : 20 }, Auto, T0.AddSeconds(s)));
    }

    [Fact]
    public void Busy_IsLeftOnlyAfterAMinuteUnderTheLowerLine_StaticThenCalmThenFull()
    {
        var d = new MotionTierDecider();
        var t = T0;
        MotionTier At(double cpu, int dt) { t = t.AddSeconds(dt); return d.Decide(Plugged with { CpuPercent = cpu }, Auto, t); }
        At(90, 0);
        Assert.Equal(MotionTier.Static, At(90, 10));
        // Under 80 but over 60: still static — that is the hysteresis.
        for (var i = 0; i < 20; i++) Assert.Equal(MotionTier.Static, At(70, 5));
        // Under 60 for a minute: calm (once the 30 s change limit allows).
        At(50, 5);
        Assert.Equal(MotionTier.Static, At(50, 50));
        Assert.Equal(MotionTier.Calm, At(50, 10));
        // Back over 60 but under 80: calm holds; it does not climb back to static.
        Assert.Equal(MotionTier.Calm, At(70, 30));
        // Under 40 for a minute: full.
        At(20, 5);
        Assert.Equal(MotionTier.Calm, At(20, 50));
        Assert.Equal(MotionTier.Full, At(20, 10));
    }

    [Fact]
    public void ChangesAtMostOncePer30s_ExceptTowardStatic()
    {
        var d = new MotionTierDecider();
        Assert.Equal(MotionTier.Calm, d.Decide(new MotionFacts(OnBattery: false, RemoteSession: true), Auto, T0));
        // The remote session ends at once, but calm holds until 30 s after the last change.
        Assert.Equal(MotionTier.Calm, d.Decide(Plugged, Auto, T0.AddSeconds(5)));
        Assert.Contains("settling", d.Reasons);
        Assert.Equal(MotionTier.Full, d.Decide(Plugged, Auto, T0.AddSeconds(30)));
        // Toward static is never held back.
        Assert.Equal(MotionTier.Static, d.Decide(Plugged with { PowerSaver = true }, Auto, T0.AddSeconds(31)));
    }

    [Fact]
    public void TheUsersChoice_AppliesAtOnce_NeverHeldByTheInterval()
    {
        // A busy machine went static at start; the user picks Always a few seconds later. Held for 30 s, a window the user
        // had just told to animate stayed still (an E2E box under load showed it: Always, and data-motion static).
        var d = new MotionTierDecider();
        var busy = new MotionFacts(OnBattery: false, CpuPercent: 5, CpuPressure: 90);
        Assert.Equal(MotionTier.Static, d.Decide(busy, Auto, T0));
        Assert.Equal(MotionTier.Full, d.Decide(busy, new MotionPageFacts(MotionPreference.Always), T0.AddSeconds(3)));
        Assert.DoesNotContain("settling", d.Reasons);
        // And back to Auto: what the machine says, at once too.
        Assert.Equal(MotionTier.Static, d.Decide(busy, Auto, T0.AddSeconds(5)));
        // Always again, on a machine that has gone quiet: full at once. Back to Auto, the machine's own rules speak, and
        // the busy rule still holds static for a minute after the CPU calms; that is its hold, never the interval's.
        Assert.Equal(MotionTier.Full, d.Decide(Plugged, new MotionPageFacts(MotionPreference.Always), T0.AddSeconds(6)));
        Assert.Equal(MotionTier.Static, d.Decide(Plugged, Auto, T0.AddSeconds(7)));
        Assert.Contains("machine busy", d.Reasons);
        Assert.DoesNotContain("settling", d.Reasons);
    }

    [Fact]
    public void BackOnAC_StaysCalmForTwoMinutes()
    {
        var d = new MotionTierDecider();
        Assert.Equal(MotionTier.Calm, d.Decide(new MotionFacts(OnBattery: true, BatteryPercent: 70), Auto, T0));
        Assert.Equal(MotionTier.Calm, d.Decide(Plugged, Auto, T0.AddSeconds(60)));
        Assert.Contains("just plugged in", d.Reasons);
        Assert.Equal(MotionTier.Calm, d.Decide(Plugged, Auto, T0.AddSeconds(119)));
        Assert.Equal(MotionTier.Full, d.Decide(Plugged, Auto, T0.AddSeconds(120)));
    }

    [Fact]
    public void AHotMachine_StaysStaticFiveMinutesAfterItCools()
    {
        var d = new MotionTierDecider();
        Assert.Equal(MotionTier.Static, d.Decide(Plugged with { Thermal = ThermalLevel.Serious }, Auto, T0));
        Assert.Equal(MotionTier.Static, d.Decide(Plugged with { Thermal = ThermalLevel.Nominal }, Auto, T0.AddMinutes(4)));
        Assert.Equal(MotionTier.Full, d.Decide(Plugged with { Thermal = ThermalLevel.Nominal }, Auto, T0.AddMinutes(5)));
    }

    [Fact]
    public void AMissedCpuSample_HoldsTheBusyTier()
    {
        var d = new MotionTierDecider();
        d.Decide(Plugged with { CpuPercent = 95 }, Auto, T0);
        Assert.Equal(MotionTier.Static, d.Decide(Plugged with { CpuPercent = 95 }, Auto, T0.AddSeconds(10)));
        Assert.Equal(MotionTier.Static, d.Decide(Plugged with { CpuPercent = null }, Auto, T0.AddSeconds(300)));
    }
}
