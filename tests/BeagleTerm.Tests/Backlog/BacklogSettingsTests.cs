using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>This host's backlog settings: <c>backlog.kdl</c> beside the backlog, then the variables, then the defaults.</summary>
public sealed class BacklogSettingsTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-settings");
    private readonly List<string> _log = [];

    public void Dispose() => _temp.Dispose();

    private BacklogSettings Read(string? file, string? plans = null, string? max = null)
    {
        if (file is not null) File.WriteAllText(Path.Combine(_temp.Path, BacklogSettings.FileName), file);
        return BacklogSettings.In(_temp.Path,
            name => name switch { BacklogSettings.PlansVariable => plans, BacklogSettings.MaxRunningVariable => max, _ => null }, _log.Add).Now;
    }

    [Theory]
    [InlineData(null, false, null)]
    [InlineData("", false, null)]
    [InlineData("plans \"on\"\n", true, null)]
    [InlineData("plans \"off\"\n", false, null)]
    [InlineData("max-running \"3\"\n", false, 3)]
    [InlineData("// planning\nlater \"a\" \"b\" { more \"c\" }\nplans \"on\"\nmax-running \"64\"", true, 64)]
    public void TheFileDecides(string? file, bool plans, int? max)
    {
        Assert.Equal(new BacklogSettings(plans, max), Read(file));
        Assert.Empty(_log);
    }

    [Theory]
    [InlineData("plans \"off\"\nmax-running \"1\"", "on", "5", false, 1)]
    [InlineData("plans \"on\"\nmax-running \"4\"", "off", "1", true, 4)]
    public void TheFileWinsOverTheVariables(string file, string plansVariable, string maxVariable, bool plans, int max) =>
        Assert.Equal(new BacklogSettings(plans, max), Read(file, plansVariable, maxVariable));

    [Theory]
    [InlineData(null, "on", "5", true, 5)]
    [InlineData("plans \"on\"", null, "5", true, 5)]
    [InlineData("max-running \"3\"", "on", null, true, 3)]
    [InlineData(null, "off", "0", false, null)]
    [InlineData(null, null, "many", false, null)]
    [InlineData(null, null, "100", false, 64)]
    public void AVariableCountsForWhatTheFileLeavesOut(string? file, string? plansVariable, string? maxVariable, bool plans, int? max) =>
        Assert.Equal(new BacklogSettings(plans, max), Read(file, plansVariable, maxVariable));

    [Theory]
    [InlineData("plans on")]
    [InlineData("plans \"yes\"")]
    [InlineData("plans \"on")]
    [InlineData("= on")]
    [InlineData("plans \"off\"\nmax-running \"0\"")]
    [InlineData("max-running \"65\"")]
    [InlineData("leftover-after \"0\"")]
    [InlineData("leftover-after \"1000\"")]
    [InlineData("max-running 3")]
    [InlineData("free-waits \"never\"")]
    [InlineData("max-running \"-1\"\nplans \"off\"")]
    public void AFileNobodyUnderstandsStartsNothingWithoutAPlan(string file)
    {
        Assert.Equal(new BacklogSettings(true, 2) { FreeWaitsAtOnce = false }, Read(file));
        Assert.Contains(BacklogSettings.FileName, Assert.Single(_log));
    }

    [Fact]
    public void ABranchIsLeftOverAfterADayOrWhatTheFileSays() =>
        Assert.Equal((TimeSpan.FromHours(24), TimeSpan.FromHours(6)), (Read(null).LeftoverAfter, Read("leftover-after \"6\"").LeftoverAfter));

    [Fact]
    public void AnAgentThatOnlyWaitsFreesItsSlotAtOnce_UnlessTheFileSaysWhenQuiet() =>
        Assert.Equal((true, true, false), (Read(null).FreeWaitsAtOnce, Read("free-waits \"at-once\"").FreeWaitsAtOnce, Read("free-waits \"when-quiet\"").FreeWaitsAtOnce));

    [Fact]
    public void AFolderThatIsNotThereIsNoSetting() =>
        Assert.Equal(new BacklogSettings(false, null), BacklogSettings.In(Path.Combine(_temp.Path, "none"), _ => null, _log.Add).Now);
}
