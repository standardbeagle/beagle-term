using BeagleTerm.SessionServer.Settings;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Settings;

/// <summary>One settings file, changed by hand and by the product while it is in use.</summary>
public sealed class SettingsFileTests : IDisposable
{
    private sealed record Two(int A, int B);

    private readonly TestTempDir _temp = TestTempDir.Create("settings-file");
    private readonly List<string> _log = [];
    private readonly SettingsFile<Two> _settings;
    private int _told;

    public SettingsFileTests()
    {
        _settings = Open();
        _settings.Changed = () => _told++;
    }

    public void Dispose() => _temp.Dispose();

    private string File_ => Path.Combine(_temp.Path, "two.kdl");
    private SettingsFile<Two> Open() => new(File_, () => new Two(1, 1), (s, name, value) => name switch
    {
        "a" => s with { A = int.TryParse(value, out var n) ? n : throw new FormatException("a is a number") },
        "b" => s with { B = int.TryParse(value, out var n) ? n : throw new FormatException("b is a number") },
        _ => s,
    }, _log.Add);

    private void Put(string text)
    {
        File.WriteAllText(File_, text);
        _settings.Look();
        _settings.Look();
    }

    [Fact]
    public void AChangedFileCounts_OnceTwoLooksFoundTheSame_AndIsToldOnce()
    {
        File.WriteAllText(File_, "a \"2\"");
        _settings.Look();
        Assert.Equal((new Two(1, 1), 0), (_settings.Now, _told));
        File.WriteAllText(File_, "a \"2\"\nb \"3\"");
        _settings.Look();
        Assert.Equal((new Two(1, 1), 0), (_settings.Now, _told));
        _settings.Look();
        _settings.Look();
        Assert.Equal((new Two(2, 3), 1), (_settings.Now, _told));
        Put("a \"2\"\nb \"3\"\n// a comment");
        Assert.Equal(1, _told);
        File.Delete(File_);
        _settings.Look();
        _settings.Look();
        Assert.Equal((new Two(1, 1), 2), (_settings.Now, _told));
    }

    [Theory]
    [InlineData("a \"5\"\nb \"x\"")]
    [InlineData("a \"5\"\nb 3")]
    [InlineData("a \"5\"\nb \"3")]
    public void ABrokenFileChangesNothing_AndSaysSoUntilItIsMended(string broken)
    {
        Put("a \"2\"");
        Put(broken);
        Assert.Equal(new Two(2, 1), _settings.Now);
        Assert.Contains("two.kdl can't be used, and what it said before still counts", _settings.Problem);
        Assert.Equal(_settings.Problem, _log[^1]);
        Assert.Equal(2, _told);
        // Nor does a write go over what the user meant there.
        Assert.Equal(_settings.Problem, _settings.Write("a", "7"));
        Assert.Equal(broken, File.ReadAllText(File_));
        Put("a \"5\"");
        Assert.Equal((new Two(5, 1), null), (_settings.Now, _settings.Problem));
    }

    [Fact]
    public void AFileOverTheLimitIsBroken()
    {
        Put("a \"2\"");
        Put("a \"3\"\n" + new string(' ', SettingsFile<Two>.MaxChars));
        Assert.Equal(new Two(2, 1), _settings.Now);
        Assert.Contains("longer than", _settings.Problem);
    }

    [Theory]
    [InlineData(null, "a \"9\"\n")]
    [InlineData("b \"3\"", "b \"3\"\na \"9\"\n")]
    [InlineData("// mine\na \"2\" // for now\nother \"x\"\n", "// mine\na \"9\" // for now\nother \"x\"\n")]
    [InlineData("a \"1\"\na \"2\"\n", "a \"1\"\na \"9\"\n")]
    [InlineData("/* \na \"2\"\n*/\n", "/* \na \"2\"\n*/\na \"9\"\n")]
    public void AWriteKeepsTheRestOfTheFile_CountsAtOnce_AndHoldsForTheNextServer(string? before, string after)
    {
        if (before is not null) Put(before);
        var told = _told;
        Assert.Null(_settings.Write("a", "9"));
        Assert.Equal(after, File.ReadAllText(File_));
        Assert.Equal((9, told + 1), (_settings.Now.A, _told));
        Assert.Equal(_settings.Now, Open().Now);
        Assert.Equal([File_], Directory.GetFiles(_temp.Path));
    }

    [Fact]
    public void AWriteThatCantBeSavedChangesNothing()
    {
        Directory.CreateDirectory(File_);
        Assert.NotNull(_settings.Write("a", "9"));
        Assert.Equal((new Two(1, 1), 0), (_settings.Now, _told));
    }
}
