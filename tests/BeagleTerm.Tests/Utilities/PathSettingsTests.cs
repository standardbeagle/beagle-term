using System.Text.Json;
using BeagleTerm.Utilities;
using Xunit;

// Not BeagleTerm.Tests.Utilities: see SocketPathBuilderTests for why.
namespace BeagleTerm.Tests.Sockets;

/// <summary>
/// <see cref="PathSettings"/> and the socket-path rules against <c>tests/fixtures/paths-vectors.json</c>.
/// bctl's Go mirror (<c>tools/bctl/paths_test.go</c>) reads the same file, so the two
/// implementations cannot drift apart without one of them going red. The vectors' expected values
/// were produced by a third, independent model of the rules, not by either implementation.
/// Pure: every input is explicit, nothing reads this process's environment.
/// </summary>
public sealed class PathSettingsTests
{
    private const string FileName = "/home/u/.config/beagleterm/paths.conf";

    private static JsonElement Vectors()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var text = File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", "paths-vectors.json"));
        return JsonDocument.Parse(text).RootElement;
    }

    public static TheoryData<string> SettingsCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors().GetProperty("settings").EnumerateArray()) data.Add(c.GetProperty("name").GetString()!);
        return data;
    }

    public static TheoryData<string> SocketCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors().GetProperty("sockets").EnumerateArray()) data.Add(c.GetProperty("name").GetString()!);
        return data;
    }

    public static TheoryData<string> InstanceCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors().GetProperty("instances").EnumerateArray()) data.Add(c.GetProperty("name").GetString()!);
        return data;
    }

    public static TheoryData<string> UserTagCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors().GetProperty("userTags").EnumerateArray()) data.Add(c.GetProperty("name").GetString()!);
        return data;
    }

    private static JsonElement Case(string section, string name)
        => Vectors().GetProperty(section).EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);

    // The vectors are POSIX paths; a Windows host would not call "/rt" rooted the same way
    // (it is, as drive-relative), and Path.Combine would join with '\'. Compare separator-blind.
    private static string Slashes(string path) => path.Replace('\\', '/');

    [Theory]
    [MemberData(nameof(SettingsCases))]
    public void Settings_MatchTheSharedVectors(string name)
    {
        var c = Case("settings", name);
        var home = Vectors().GetProperty("home").GetString()!;
        var env = c.GetProperty("env").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
        var file = c.GetProperty("file").ValueKind == JsonValueKind.Null ? null : c.GetProperty("file").GetString();

        var settings = PathSettings.Resolve(v => env.GetValueOrDefault(v), FileName, file, home);

        var expected = c.GetProperty("expected").EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        foreach (var info in PathSettings.All)
        {
            var actual = settings.Get(info.Setting);
            if (!expected.TryGetValue(info.Key, out var want))
            {
                Assert.True(actual is null, $"{info.Key}: expected default, got {actual}");
                continue;
            }
            Assert.NotNull(actual);
            Assert.Equal(want[0].GetString(), Slashes(actual!.Value));
            var source = want[1].GetString()!;
            Assert.Equal(source.StartsWith("F:", StringComparison.Ordinal) ? $"{FileName}:{source[2..]}" : source, actual.Source);
        }
        Assert.Equal(c.GetProperty("problems").GetInt32(), settings.Problems.Count);
    }

    [Theory]
    [MemberData(nameof(SocketCases))]
    public void SocketPath_MatchesTheSharedVectors(string name)
    {
        var c = Case("sockets", name);
        var i = c.GetProperty("input");
        string? S(string key) => i.GetProperty(key).ValueKind == JsonValueKind.Null ? null : i.GetProperty(key).GetString();
        var inputs = new SocketPathBuilder.SocketInputs(S("runtimeRoot"), S("xdgRuntimeDir"), S("tempDir")!, S("userTag")!, S("instance")!);
        var socketName = c.GetProperty("socketName").GetString()!;

        if (c.GetProperty("expected").ValueKind == JsonValueKind.Null)
        {
            var ex = Assert.Throws<SocketPathTooLongException>(() => SocketPathBuilder.Build(socketName, inputs));
            Assert.Equal(inputs.RuntimeRoot is not null, ex.Configured);
            Assert.Contains("BEAGLE_RUNTIME_DIR", ex.Message);
            return;
        }
        Assert.Equal(c.GetProperty("expected").GetString(), Slashes(SocketPathBuilder.Build(socketName, inputs)));
    }

    /// <summary>The user part of a fallback socket directory is the account name, here, in bctl and in the host prologue.</summary>
    [Theory]
    [MemberData(nameof(UserTagCases))]
    public void UserTag_MatchesTheSharedVectors(string name)
    {
        var c = Case("userTags", name);
        var env = c.GetProperty("env").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
        var account = c.GetProperty("account").ValueKind == JsonValueKind.Null ? null : c.GetProperty("account").GetString();

        Assert.Equal(c.GetProperty("expected").GetString(), SocketPathBuilder.UserTagFrom(k => env.GetValueOrDefault(k), account,
            c.GetProperty("os").GetString() == "windows" ? null : c.GetProperty("uid").GetUInt32()));
    }

    /// <summary>
    /// An instance name normalises, names its server directory and its per-instance directories the
    /// same way here, in bctl (paths_test.go) and on a host (RemoteHostLayoutShellTests).
    /// </summary>
    [Theory]
    [MemberData(nameof(InstanceCases))]
    public void Instance_MatchesTheSharedVectors(string name)
    {
        var c = Case("instances", name);
        var input = c.GetProperty("input").GetString();
        var root = Vectors().GetProperty("instanceRoot").GetString()!;

        Assert.Equal(c.GetProperty("normalized").GetString(), BeagleTermPaths.Normalize(input));
        // Normalized again on the far side (the daemon reads BEAGLETERM_INSTANCE): it must be a fixed point.
        Assert.Equal(BeagleTermPaths.Normalize(input), BeagleTermPaths.Normalize(BeagleTermPaths.Normalize(input)));
        Assert.Equal(c.GetProperty("serverDirName").GetString(), BeagleTermPaths.ServerDirNameFor(input));
        Assert.Equal(c.GetProperty("instanceDirectory").GetString(), Slashes(BeagleTermPaths.InstanceDirectory(root, input)));
        // state follows the same rule: control.json is one per instance.
        var settings = PathSettings.Resolve(_ => null, FileName, $"state = {root}\n", "/home/u");
        Assert.Equal(c.GetProperty("instanceDirectory").GetString(), Slashes(BeagleTermPaths.StateDirectoryFor(input, settings)));
    }

    /// <summary>
    /// The control socket discovery file used to be one per user, so the last window to start
    /// overwrote every other instance's and bctl drove the wrong window.
    /// </summary>
    [Fact]
    public void StateDirectory_IsPerInstance_AndTheDefaultKeepsTheHistoricalPath()
    {
        var none = PathSettings.Resolve(_ => null, FileName, null, "/home/u");
        Assert.Equal("/home/u/.local/state/beagle-term", Slashes(BeagleTermPaths.StateRoot(none, null, "/home/u")));
        Assert.Equal("/xdg/beagle-term", Slashes(BeagleTermPaths.StateRoot(none, "/xdg", "/home/u")));

        var moved = PathSettings.Resolve(_ => null, FileName, "state = /s\n", "/home/u");
        Assert.Equal("/s", Slashes(BeagleTermPaths.StateDirectoryFor("default", moved)));
        Assert.Equal("/s/instances/e2e", Slashes(BeagleTermPaths.StateDirectoryFor("e2e", moved)));
        Assert.NotEqual(BeagleTermPaths.StateDirectoryFor("dev", none), BeagleTermPaths.StateDirectoryFor("default", none));
    }

    /// <summary>The fixture's own constant must be the code's, or every vector tests a different limit.</summary>
    [Fact]
    public void Vectors_UseTheCodesSocketLimit()
        => Assert.Equal(SocketPathBuilder.MaxSocketPathBytes, Vectors().GetProperty("maxSocketPathBytes").GetInt32());

    [Fact]
    public void SocketPathTooLong_IsAnIOException_SoExistingHandlersStillCatchIt()
        => Assert.IsAssignableFrom<IOException>(new SocketPathTooLongException("/x", configured: false));

    /// <summary>A named instance under a configured root never shares the default's directory.</summary>
    [Fact]
    public void ConfiguredRoots_KeepInstancesApart()
    {
        var settings = PathSettings.Resolve(_ => null, FileName, "data = /d\nlogs = /l\ntranscripts = /t\n", "/home/u");

        Assert.Equal("/d", Slashes(BeagleTermPaths.DataDirectoryFor("default", settings)));
        Assert.Equal("/d/instances/e2e", Slashes(BeagleTermPaths.DataDirectoryFor("e2e", settings)));
        Assert.Equal("/l/instances/dev", Slashes(BeagleTermPaths.LogDirectoryFor("dev", settings)));
        Assert.Equal("/t/instances/dev", Slashes(BeagleTermPaths.TranscriptDirectoryFor("dev", settings)!));
    }

    /// <summary>
    /// The pre-existing exact variables keep meaning exactly that directory, even for a named
    /// instance: the E2E runner and in-process test daemons point one process at one place with them.
    /// </summary>
    [Fact]
    public void ExactVariables_AreNotInstanceScoped()
    {
        var settings = PathSettings.Resolve(
            v => v == "BEAGLE_TRANSCRIPT_DIR" ? "/exact" : null, FileName, null, "/home/u");

        Assert.Equal("/exact", Slashes(BeagleTermPaths.TranscriptDirectoryFor("e2e", settings)!));
    }

    [Fact]
    public void TranscriptsOff_DisablesThem()
    {
        var settings = PathSettings.Resolve(_ => null, FileName, "transcripts = off\n", "/home/u");
        Assert.Null(BeagleTermPaths.TranscriptDirectoryFor("default", settings));
    }

    [Fact]
    public void ServerLog_FollowsTheLogsSetting_AndTheExactVariableStillWins()
    {
        var moved = PathSettings.Resolve(_ => null, FileName, "logs = /l\n", "/home/u");
        var none = PathSettings.Resolve(_ => null, FileName, null, "/home/u");

        Assert.Equal("/l/instances/dev/server.log", Slashes(BeagleTermPaths.ServerLogPathFor(null, "dev", "/home/u", moved)));
        Assert.Equal("/home/u/.beagle-term-dev/server.log", Slashes(BeagleTermPaths.ServerLogPathFor(null, "dev", "/home/u", none, windowsLogRoot: null)));
        Assert.EndsWith("exact.log", BeagleTermPaths.ServerLogPathFor("/x/exact.log", "dev", "/home/u", moved));
    }
}
