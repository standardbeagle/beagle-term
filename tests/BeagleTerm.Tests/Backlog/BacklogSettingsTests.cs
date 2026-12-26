using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>Whether this host's items need a plan first: the variable, then <c>backlog.kdl</c> beside the backlog.</summary>
public sealed class BacklogSettingsTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-settings");
    private readonly List<string> _log = [];

    public void Dispose() => _temp.Dispose();

    private bool Read(string? file, string? variable = null)
    {
        if (file is not null) File.WriteAllText(Path.Combine(_temp.Path, BacklogSettings.FileName), file);
        return BacklogSettings.PlansFirst(_temp.Path, variable, _log.Add);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("plans \"on\"\n", true)]
    [InlineData("plans \"off\"\n", false)]
    [InlineData("// planning\nlater \"a\" \"b\" { more \"c\" }\nplans \"on\"", true)]
    public void TheFileDecidesWithoutTheVariable(string? file, bool on)
    {
        Assert.Equal(on, Read(file));
        Assert.Empty(_log);
    }

    [Theory]
    [InlineData("on", "plans \"off\"", true)]
    [InlineData("off", "plans \"on\"", false)]
    [InlineData(" ", "plans \"on\"", true)]
    public void AVariableThatIsSetWins(string variable, string file, bool on) => Assert.Equal(on, Read(file, variable));

    [Theory]
    [InlineData("plans on")]
    [InlineData("plans \"yes\"")]
    [InlineData("plans \"on")]
    [InlineData("= on")]
    public void AFileNobodyUnderstandsStartsNothingWithoutAPlan(string file)
    {
        Assert.True(Read(file));
        Assert.Contains(BacklogSettings.FileName, Assert.Single(_log));
    }

    [Fact]
    public void AFolderThatIsNotThereIsNoSetting() =>
        Assert.False(BacklogSettings.PlansFirst(Path.Combine(_temp.Path, "none"), null, _log.Add));
}
