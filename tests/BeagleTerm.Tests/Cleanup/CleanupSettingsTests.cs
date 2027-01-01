using BeagleTerm.SessionServer.Cleanup;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Cleanup;

public sealed class CleanupSettingsTests
{
    private static CleanupSettings Of(params (string Name, string Value)[] lines) => lines.Aggregate(new CleanupSettings(), (s, l) => CleanupSettings.Set(s, l.Name, l.Value));

    [Fact]
    public void WithoutAFile_NothingWaitsForADay()
    {
        var s = new CleanupSettings();
        Assert.All([s.TranscriptIdle, s.OriginalKept, s.FolderIdle, s.CacheIdle, s.FullIdle], age => Assert.InRange(age, TimeSpan.FromHours(1), TimeSpan.FromHours(23)));
    }

    [SkippableFact]
    public void TheKeepList_CoversAPathAndWhatIsUnderIt()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "paths of Linux");
        var s = Of(("keep", "/work/data the measurements"), ("keep", "/work/run-*/log for the report"));
        Assert.Equal("the keep list: the measurements", s.KeepsPath("/work/data/a/b"));
        Assert.Equal("the keep list: for the report", s.KeepsPath("/work/run-7/log"));
        Assert.Null(s.KeepsPath("/work/data2"));
        Assert.True(s.KeepsInside("/work"));
        Assert.True(s.KeepsInside("/work/run-7"));
        Assert.False(s.KeepsInside("/work/other"));
    }

    [SkippableTheory]
    [InlineData("folder", "/")]
    [InlineData("folder", "/home")]
    [InlineData("folder", "work")]
    [InlineData("folder", "/work/../etc")]
    [InlineData("keep", "/work")] // no reason
    [InlineData("keep", "work because")]
    [InlineData("kep", "/work because")]
    [InlineData("folder-idle-hours", "0")]
    [InlineData("original-hours", "soon")]
    [InlineData("transcripts", "maybe")]
    [InlineData("full-percent", "101")]
    public void AMistake_IsRefused(string name, string value)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "paths of Linux");
        Assert.Throws<FormatException>(() => Of((name, value)));
    }

    [SkippableFact]
    public void AHomeFolder_IsNoTemporaryFolder()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "paths of Linux");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Throws<FormatException>(() => Of(("folder", home)));
        // The one of a setting nobody wrote, TMPDIR's, is asked the same before anything in it is looked at.
        Assert.False(CleanupSettings.IsTemporary(home));
        Assert.False(CleanupSettings.IsTemporary("/"));
        Assert.True(CleanupSettings.IsTemporary(home + "/scratch"));
        Assert.Equal(home + "/scratch", Of(("folder", home + "/scratch only=run-*")).Folders[^1].Path);
    }

    [Fact]
    public void AFileWithAMistakeAtTheStart_JudgesNothing()
    {
        using var dir = TestTempDir.Create("cleanup-settings");
        File.WriteAllText(dir.File(CleanupSettings.FileName), "kep \"/work because\"\n");
        var file = CleanupSettings.In(dir, static _ => { });
        Assert.True(file.Now.Broken);
        Assert.NotNull(file.Problem);
    }
}
