using BeagleTerm.App.Updates;
using Xunit;

namespace BeagleTerm.Tests.Updates;

public class InstallHoldersTests
{
    private const string Install = @"C:\Apps\BeagleTerm\current";

    [Theory]
    [InlineData(@"C:\Data\beagle-term\server-images\1f2e\BeagleTerm.SessionServer.dll", false)]
    [InlineData(@"c:\apps\beagleterm\current\BeagleTerm.SessionServer.dll", true)]
    [InlineData(@"C:\Apps\BeagleTerm\current.old\BeagleTerm.SessionServer.dll", false)]
    public void AServerHoldsTheFolderItsFilesAreLoadedFrom(string daemon, bool holds) =>
        Assert.Equal(holds, InstallHolders.Holds(42, Install, _ => [@"C:\Program Files\dotnet\dotnet.exe", daemon], _ => { }));

    [Fact]
    public void AServerThatIsGoneHoldsNothing_AndOneThatCannotBeAskedMay()
    {
        var said = new List<string>();
        Assert.False(InstallHolders.Holds(42, Install, _ => null, said.Add));
        Assert.Empty(said);
        Assert.True(InstallHolders.Holds(42, Install, _ => throw new System.ComponentModel.Win32Exception(5), said.Add));
        Assert.Contains("pid 42", Assert.Single(said));
    }

    /// <summary>The real question, asked of this process: its own folder, and one beside it.</summary>
    [Fact]
    public void TheFilesOfARunningProcessAreFound()
    {
        var own = Path.GetDirectoryName(Environment.ProcessPath)!;
        Assert.True(InstallHolders.Holds(Environment.ProcessId, own, InstallHolders.ModulesOf, _ => { }));
        Assert.False(InstallHolders.Holds(Environment.ProcessId, own + "-other", InstallHolders.ModulesOf, _ => { }));
        Assert.Null(InstallHolders.ModulesOf(int.MaxValue));
    }
}
