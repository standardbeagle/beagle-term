using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// The temp directory of a CI runner is long before a test adds anything, and a socket path has 100 bytes. The tests that
/// bind sockets passed on every machine they were tried on, and 37 of them failed on the Windows runner
/// (<see cref="SocketPathTooLongException"/>) and one on a Linux one, where the merge of nine changes was the first to
/// run them. These use temp directories as long as the runners' own, on any machine.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class LongTempRootTests
{
    /// <summary>As long as the Windows runner's own (<c>RUNNER_TEMP</c>).</summary>
    private const string WindowsRunner = @"C:\sb-runner\_work\_temp";

    /// <summary>As long as the longest Linux runner's own.</summary>
    private const string LinuxRunner = "/srv/builders/actions-runner-host10/_work/_temps";

    private static string Socket(string temp, string user, string instance, string name) =>
        SocketPathBuilder.Build(name, new SocketPathBuilder.SocketInputs(null, null, temp, user, instance));

    /// <summary>A Windows user's own temp directory, with the longest name an account can have.</summary>
    private const string WindowsUser = @"C:\Users\a-twenty-char-user-1\AppData\Local\Temp";

    [Theory]
    [InlineData(WindowsRunner, "BUILD4$")]
    [InlineData(WindowsUser, "a-twenty-char-user-1")]
    public void ASocketFits_InAShortDirectory_UnderAWindowsTemp(string windowsTemp, string user)
    {
        var dir = windowsTemp + new string('x', ShortSocketDir.AddedLength);
        foreach (var temp in new[] { dir, dir + "/t" }) // the tests that need a home beside it take a subdirectory
        foreach (var instance in new[] { "default", "e2e" })
        foreach (var name in new[] { "local-server", "0f8fad5b-d9cb-469f-a165-70867728950e" })
        {
            var path = Socket(temp, user, instance, name);
            Assert.StartsWith(temp, path, StringComparison.Ordinal);
            Assert.True(path.Length <= SocketPathBuilder.MaxSocketPathBytes, path);
        }
    }

    /// <summary>What the run used to add under that directory, which is what the test above would have found.</summary>
    [Fact]
    public void ASocketDidNotFit_InADirectoryOfTheRunRoot_AsItWas()
    {
        var dir = WindowsRunner + @"\beagle-run-testhost-25952-opdiwlzs.umh\ns-658db91392c0";
        Assert.Throws<SocketPathTooLongException>(() => Socket(dir, "BUILD4$", "default", "local-server"));
    }

    /// <summary>A Linux runner's temp, and macOS's, leave no room for a process's own endpoints: those tests go to /tmp.</summary>
    [Theory]
    [InlineData(LinuxRunner, false)]
    [InlineData("/var/folders/zz/zyxvpxvq6csfxvn_n0000000000000/T/", false)]
    [InlineData("/run/user/1000", true)]
    [InlineData("/work/fr.XXXXXX/t", true)]
    public void AParent_HasRoom_OnlyWhenARuntimeEndpointFitsUnderIt(string parent, bool room) =>
        Assert.Equal(room, ShortSocketDir.HasRoom(parent));

    /// <summary>The real helpers, with this process's temp directory at least as long as a runner's.</summary>
    [Fact]
    public void ThePrivateNamespace_WorksUnderATempDirectoryAsLongAsARunners()
    {
        var windows = OperatingSystem.IsWindows();
        var prior = new[] { "TMPDIR", "TMP", "XDG_RUNTIME_DIR" }.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        using var outer = ShortSocketDir.Create("long");
        try
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
            var temp = Path.GetDirectoryName(Path.GetDirectoryName(outer.Path))!; // where Windows makes one: its temp directory
            if (!windows || temp.Length < WindowsRunner.Length)
            {
                var pad = (windows ? WindowsRunner : LinuxRunner).Length - outer.Path.Length - 1;
                temp = Directory.CreateDirectory(outer.File(new string('x', Math.Max(1, pad)))).FullName;
                Environment.SetEnvironmentVariable("TMPDIR", temp);
                Environment.SetEnvironmentVariable("TMP", temp); // what Windows reads
            }
            Assert.True(temp.Length >= (windows ? WindowsRunner : LinuxRunner).Length, temp);

            using (var plain = ShortSocketDir.Create("a-label-longer-than-any-path-has-room-for"))
            {
                if (windows) Assert.True(plain.Path.Length <= temp.Length + ShortSocketDir.AddedLength, plain.Path);
                else Assert.True(RuntimeTempDirectory.Fits(plain.File(RuntimeTempDirectory.DirName)), plain.Path);
            }

            // Its constructor builds the daemon's socket path, and throws when that does not fit.
            using var ns = new PrivateTempNamespace();
            Assert.True(Directory.Exists(ns.Temp));
        }
        finally
        {
            foreach (var (k, v) in prior) Environment.SetEnvironmentVariable(k, v);
        }
    }
}
