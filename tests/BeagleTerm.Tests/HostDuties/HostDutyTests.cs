using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.HostDuties;

/// <summary>The lifecycle every host duty shares (<see cref="HostDuty"/>): its mode, its settings file, when a pass is made.</summary>
public class HostDutyTests
{
    [Fact]
    public async Task TheDutysOwnSettings_AreKeptBesideTheMode()
    {
        using var dir = TestTempDir.Create("host-duty");
        var path = Path.Combine(dir.Path, "duty.json");
        using var first = new HostDuty("test", HostDutyMode.Report, settingsPath: path) { AddSettings = s => s["limit"] = 3 };
        Assert.True(await first.SaveAsync());
        Assert.Equal("""{"limit":3}""", await File.ReadAllTextAsync(path)); // nobody chose a mode: the default stays free to change
        Assert.True(await first.SetModeAsync(HostDutyMode.Off));

        using var second = new HostDuty("test", HostDutyMode.Report, settingsPath: path);
        Assert.Equal(HostDutyMode.Off, second.Mode);
        Assert.Equal(3, second.Saved.GetProperty("limit").GetInt32());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{ not json")]
    [InlineData("""{"mode":7}""")]
    public async Task ASettingsFileThatSaysNothing_LeavesTheDefault(string text)
    {
        using var dir = TestTempDir.Create("host-duty");
        var path = Path.Combine(dir.Path, "duty.json");
        await File.WriteAllTextAsync(path, text);
        using var duty = new HostDuty("test", HostDutyMode.Report, settingsPath: path);
        Assert.Equal(HostDutyMode.Report, duty.Mode);
    }

    /// <summary>Each look asks for the mode and the hand-over first; the pass is made only when neither forbids it.</summary>
    [Fact]
    public async Task APassIsMade_OnlyWhileTheDutyIsOnAndTheServerHasItsTerminals()
    {
        var time = new FakeTimeProvider();
        var handedOver = false;
        using var asked = new SemaphoreSlim(0);
        using var passed = new SemaphoreSlim(0);
        using var duty = new HostDuty("test", HostDutyMode.Auto, time: time, handedOver: () => { asked.Release(); return handedOver; });
        duty.Start(TimeSpan.FromMinutes(1), _ => { passed.Release(); return Task.CompletedTask; });

        async Task LookAsync()
        {
            // The loop makes its timer on another thread: advance until it has looked.
            using var hang = new CancellationTokenSource(TestTimeouts.Hang);
            do time.Advance(TimeSpan.FromMinutes(1));
            while (!await asked.WaitAsync(TimeSpan.FromMilliseconds(20), hang.Token));
        }

        await LookAsync();
        Assert.True(await passed.WaitAsync(TestTimeouts.Hang));
        handedOver = true;
        while (asked.Wait(0) || passed.Wait(0)) { }
        await LookAsync();
        await LookAsync();
        Assert.Equal(0, passed.CurrentCount);
    }
}
