using BeagleTerm.App;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>After an update restart Windows starts the app twice; one window opens (model window-start).</summary>
public class WindowStartTests
{
    private readonly string _instance = "t" + Guid.NewGuid().ToString("N")[..12];

    private WindowStart? Enter(StartedBy by) => WindowStart.Enter(by, _instance);

    [Theory]
    [InlineData(StartedBy.WindowsRestart, StartedBy.SignIn)]
    [InlineData(StartedBy.SignIn, StartedBy.WindowsRestart)]
    [InlineData(StartedBy.User, StartedBy.SignIn)]
    [InlineData(StartedBy.SignIn, StartedBy.SignIn)]
    public void TheSecondStart_EndsWithoutAWindow(StartedBy first, StartedBy second)
    {
        using (var window = Enter(first))
        {
            Assert.NotNull(window);
            Assert.Null(Enter(second));
        }
        // The one that ended left nothing behind that keeps the next from opening.
        using var next = Enter(second);
        Assert.NotNull(next);
    }

    [Theory]
    [InlineData(StartedBy.User, StartedBy.User)]
    [InlineData(StartedBy.SignIn, StartedBy.User)]
    [InlineData(StartedBy.WindowsRestart, StartedBy.User)]
    [InlineData(StartedBy.WindowsRestart, StartedBy.WindowsRestart)] // two were open before the restart
    [InlineData(StartedBy.User, StartedBy.WindowsRestart)]
    public void AWindowTheUserOpens_OrHadOpen_IsNotRefused(StartedBy first, StartedBy second)
    {
        using var one = Enter(first);
        using var two = Enter(second);
        Assert.NotNull(one);
        Assert.NotNull(two);
    }

    [Fact]
    public void AnotherInstancesWindow_IsNotThisOnes()
    {
        using var other = WindowStart.Enter(StartedBy.User, _instance + "b");
        using var mine = Enter(StartedBy.SignIn);
        Assert.NotNull(mine);
    }

    [Fact]
    public async Task BothAtTheSameMoment_OpenOneWindow()
    {
        for (var round = 0; round < 100; round++)
        {
            using var together = new Barrier(2);
            Task<WindowStart?> Start(StartedBy by) => Task.Run(() =>
            {
                together.SignalAndWait(TestTimeouts.Hang);
                return Enter(by);
            });
            var starts = await Task.WhenAll(Start(StartedBy.SignIn), Start(StartedBy.WindowsRestart)).WaitAsync(TestTimeouts.Hang);
            foreach (var start in starts) start?.Dispose();
            Assert.Single(starts, s => s is not null);
        }
    }

    [Fact]
    public void WhoStartedIt_IsReadFromTheCommand_AndTryAgainIsTheUser()
    {
        Assert.Equal(StartedBy.User, WindowStart.By(["--open", "wsl://"]));
        Assert.Equal(StartedBy.SignIn, WindowStart.By([WindowStart.AtSignIn]));
        Assert.Equal(StartedBy.WindowsRestart, WindowStart.By([WindowStart.AfterRestart]));
        Assert.Equal(["--open", "x"], WindowStart.AsUser([WindowStart.AtSignIn, "--open", "x", WindowStart.AfterRestart]));
    }
}
