using BeagleTerm.Motion;
using Xunit;

namespace BeagleTerm.Tests.Motion;

/// <summary>The readings behind the motion tier (<see cref="MotionFactSource"/>): each parser on the shapes it reads.</summary>
public class MotionFactSourceTests
{
    [Fact]
    public void ProcStat_IsIdlePlusIowait_OverTheFirstEightCounters()
    {
        var t = MotionFactSource.ParseProcStat("cpu  100 0 50 800 50 0 0 0 0 0");
        Assert.Equal((850UL, 1000UL), t);
        Assert.Null(MotionFactSource.ParseProcStat("cpu0 1 2 3 4 5"));
        Assert.Null(MotionFactSource.ParseProcStat("cpu x"));
    }

    [Fact]
    public void CpuPercent_IsTheBusyShareSinceTheLastSample_NullOnTheFirst()
    {
        var s = new MotionFactSource();
        Assert.Null(s.CpuPercentFrom(800, 1000));
        Assert.Equal(75, s.CpuPercentFrom(850, 1200)!.Value, 3);
        // A counter that went backwards (a resumed VM) says nothing.
        Assert.Null(s.CpuPercentFrom(10, 20));
    }

    [Fact]
    public void Pressure_IsSomeAvg10()
    {
        Assert.Equal(12.34, MotionFactSource.ParsePressureSome("some avg10=12.34 avg60=3.00 avg300=1.00 total=123"));
        Assert.Null(MotionFactSource.ParsePressureSome("full avg10=50.00 avg60=0 avg300=0 total=0"));
    }

    [Fact]
    public void Pmset_SaysTheSourceAndThePercent()
    {
        Assert.Equal((true, 87), MotionFactSource.ParsePmset("Now drawing from 'Battery Power'\n -InternalBattery-0 (id=1)\t87%; discharging; 4:10 remaining present: true"));
        Assert.Equal((false, 100), MotionFactSource.ParsePmset("Now drawing from 'AC Power'\n -InternalBattery-0 (id=1)\t100%; charged; 0:00 remaining"));
        Assert.Equal(((bool?)null, (int?)null), MotionFactSource.ParsePmset(null));
    }

    [Fact]
    public void LinuxSupplies_ADischargingSystemBatteryIsOnBattery_APeripheralsIsNot()
    {
        var root = Directory.CreateTempSubdirectory("bt-motion-ps-").FullName;
        try
        {
            void Supply(string name, params (string File, string Text)[] files)
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                foreach (var (file, text) in files) File.WriteAllText(Path.Combine(dir, file), text + "\n");
            }
            Supply("AC", ("type", "Mains"), ("online", "1"));
            Supply("BAT0", ("type", "Battery"), ("status", "Charging"), ("capacity", "64"));
            Supply("hidpp_battery_0", ("type", "Battery"), ("scope", "Device"), ("status", "Discharging"), ("capacity", "5"));
            Assert.Equal((false, 64), MotionFactSource.LinuxBattery(root));

            File.WriteAllText(Path.Combine(root, "AC", "online"), "0\n");
            File.WriteAllText(Path.Combine(root, "BAT0", "status"), "Discharging\n");
            Assert.Equal((true, 64), MotionFactSource.LinuxBattery(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LinuxSupplies_ADesktopWithMainsOnly_IsNotOnBattery_AndNoSuppliesSaysNothing()
    {
        var root = Directory.CreateTempSubdirectory("bt-motion-ps-").FullName;
        try
        {
            Assert.Equal(((bool?)null, (int?)null), MotionFactSource.LinuxBattery(root));
            var ac = Directory.CreateDirectory(Path.Combine(root, "AC")).FullName;
            File.WriteAllText(Path.Combine(ac, "type"), "Mains\n");
            File.WriteAllText(Path.Combine(ac, "online"), "1\n");
            Assert.Equal(((bool?)false, (int?)null), MotionFactSource.LinuxBattery(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Sampling_NeverThrows_OnThisMachine()
    {
        var s = new MotionFactSource();
        _ = s.Sample(DateTime.UtcNow);
        var second = s.Sample(DateTime.UtcNow);
        if (second.CpuPercent is { } cpu) Assert.InRange(cpu, 0, 100);
    }
}
