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
    private readonly string _root = Path.Combine("/tmp", "btrl-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [SkippableFact]
    public async Task ItServesWhereAClientLooks_AndLeavesNothingInTheUsersTemp()
    {
        Skip.If(OperatingSystem.IsWindows(), "no runtime temp endpoints on Windows");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");
        if (OperatingSystem.IsWindows()) return;
        var home = Directory.CreateDirectory(Path.Combine(_root, "h"), PrivateDirectory.OwnerOnly).FullName;
        var tmp = Directory.CreateDirectory(Path.Combine(_root, "t"), PrivateDirectory.OwnerOnly).FullName;
        var looked = Path.GetDirectoryName(SocketPathBuilder.Build("local-server",
            new SocketPathBuilder.SocketInputs(null, null, tmp, Environment.UserName, "default")))!;
        var rt = Path.Combine(looked, RuntimeTempDirectory.DirName);
        Assert.True(RuntimeTempDirectory.Ensure(rt));

        var psi = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { ServerDll, "--local", "--idle-shutdown", "60" },
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var setting in PathSettings.All) psi.Environment.Remove(setting.Variable);
        foreach (var name in new[] { "BEAGLETERM_INSTANCE", "UID", "XDG_RUNTIME_DIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME" })
            psi.Environment.Remove(name);
        psi.Environment["HOME"] = home;
        psi.Environment["BEAGLE_SERVER_LOG"] = Path.Combine(_root, "server.log");
        psi.Environment["BEAGLE_SPARE_HOST"] = "off";
        foreach (var (k, v) in RuntimeTempDirectory.LaunchVariables(rt, tmp)) psi.Environment[k] = v;

        using var server = Process.Start(psi)!;
        var errors = server.StandardError.ReadToEndAsync();
        try
        {
            var socket = await server.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
            Assert.True(socket is not null, server.HasExited ? await errors : "it said nothing");

            Assert.Equal(looked, Path.GetDirectoryName(socket));
            Assert.True(File.Exists(Path.Combine(looked, "local-server.info")), "nothing to find it by");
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
