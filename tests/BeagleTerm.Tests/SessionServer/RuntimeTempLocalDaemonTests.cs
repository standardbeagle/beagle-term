using System.Diagnostics;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The built local session server, started as the window starts it, on a machine with no <c>XDG_RUNTIME_DIR</c> (a Mac, a
/// container). Its socket directory is named after <c>TMPDIR</c>, which the launch points elsewhere: a server that does not
/// take the user's back binds and publishes itself inside its own private directory, where no window and no bctl
/// looks, and gives every terminal that <c>TMPDIR</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RuntimeTempLocalDaemonTests : IDisposable
{
    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "BeagleTerm.SessionServer.dll");
    // Short: socket paths under it must fit sun_path.
    private readonly ShortSocketDir _temp = ShortSocketDir.Create("rl");
    private string _root => _temp.Path;

    public void Dispose()
    {
        _temp.Dispose();
    }

    [SkippableFact]
    public async Task ItServesWhereAClientLooks_AndLeavesNothingInTheUsersTemp()
    {
        Skip.If(OperatingSystem.IsWindows(), "no runtime temp endpoints on Windows");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");
        if (OperatingSystem.IsWindows()) return;
        var home = Directory.CreateDirectory(Path.Combine(_root, "h"), PrivateDirectory.OwnerOnly).FullName;
        var tmp = Directory.CreateDirectory(Path.Combine(_root, "t"), PrivateDirectory.OwnerOnly).FullName;
        var expected = SocketPathBuilder.Build("local-server",
            new SocketPathBuilder.SocketInputs(null, null, tmp, Environment.UserName, "default"));
        var looked = Path.GetDirectoryName(expected)!;
        // Directly in the short directory: beside the socket it would be as long as this user's name makes it.
        var rt = _temp.File(RuntimeTempDirectory.DirName);
        Assert.True(RuntimeTempDirectory.Fits(rt), $"{rt} is too long for a diagnostics socket");
        Assert.True(RuntimeTempDirectory.Ensure(rt));

        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("dotnet"))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { ServerDll, "--local", "--idle-shutdown", "60" },
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var setting in PathSettings.All) psi.Environment.Remove(setting.Variable);
        foreach (var name in new[] { "BEAGLETERM_INSTANCE", "UID", "XDG_RUNTIME_DIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME" })
            psi.Environment.Remove(name);
        psi.Environment["HOME"] = home;
        psi.Environment["BEAGLE_SERVER_LOG"] = Path.Combine(_root, "server.log");
        psi.Environment["BEAGLE_SPARE_HOST"] = "off";
        // As from a git hook.
        psi.Environment["GIT_DIR"] = Path.Combine(_root, "not-ours");
        foreach (var (k, v) in RuntimeTempDirectory.LaunchVariables(rt, tmp)) psi.Environment[k] = v;

        using var server = Process.Start(psi)!;
        var errors = server.StandardError.ReadToEndAsync();
        try
        {
            var socket = await server.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
            Assert.True(socket is not null, server.HasExited ? await errors : "it said nothing");

            Assert.Equal(expected, socket);
            // Beside the socket and named after it, as a client derives it (LocalServerDiscovery.FilePath): under a long
            // temp directory both have a digest for a name, never "local-server".
            var info = Path.ChangeExtension(expected, ".info");
            Assert.True(File.Exists(info), $"nothing to find it by: no {info}, only {string.Join(", ", Directory.EnumerateFileSystemEntries(looked).Select(Path.GetFileName))}");
            Assert.Contains("no longer in the environment: GIT_DIR", File.ReadAllText(Path.Combine(_root, "server.log")));
            // Its own diagnostics socket is in the private directory, and PowerShell made no host pipe at all.
            Assert.Contains(Directory.EnumerateFileSystemEntries(rt), f => Path.GetFileName(f).StartsWith($"dotnet-diagnostic-{server.Id}-"));
            Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(tmp), f => Path.GetFileName(f) is { } n && (n.StartsWith("dotnet-diagnostic-") || n.StartsWith("CoreFxPipe_")));
        }
        finally
        {
            try { server.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await server.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        }
    }
}
