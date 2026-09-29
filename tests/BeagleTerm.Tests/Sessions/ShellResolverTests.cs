using System.Runtime.InteropServices;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Unit tests for ShellResolver static utility.
/// Tests shell detection, PATH extraction, and shell version detection.
/// </summary>
[Collection("ProcessEnvironment")] // mutates SHELL
public class ShellResolverTests
{
    [Fact]
    public void GetDefaultShell_ReturnsNonEmptyString()
    {
        var shell = ShellResolver.GetDefaultShell();

        Assert.False(string.IsNullOrEmpty(shell), "GetDefaultShell() must return a non-empty string");
    }

    [SkippableFact]
    public void GetDefaultShell_OnLinux_ReturnsShellEnvVarWhenSet()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Linux-only test");

        var shellEnv = Environment.GetEnvironmentVariable("SHELL");
        Skip.If(string.IsNullOrEmpty(shellEnv), "$SHELL not set");

        var shell = ShellResolver.GetDefaultShell();

        // If $SHELL is set and the file exists, GetDefaultShell should return it
        if (File.Exists(shellEnv))
            Assert.Equal(shellEnv, shell);
    }

    [SkippableFact]
    public void GetDefaultShell_OnLinux_FallsBackToKnownShell()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Linux-only test");

        var shell = ShellResolver.GetDefaultShell();

        // Must be a real path that exists
        Assert.True(File.Exists(shell), $"Resolved shell '{shell}' does not exist on disk");

        // Must be a recognized shell path
        var knownShells = new[] { "/bin/bash", "/bin/zsh", "/bin/sh", "/usr/bin/bash", "/usr/bin/zsh" };
        var shellEnv = Environment.GetEnvironmentVariable("SHELL");
        if (!string.IsNullOrEmpty(shellEnv) && File.Exists(shellEnv))
        {
            Assert.Equal(shellEnv, shell);
        }
        else
        {
            Assert.Contains(shell, knownShells);
        }
    }

    [SkippableFact]
    public void GetLoginShellPath_OnLinux_ReturnsPathString()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Linux-only test");

        var path = ShellResolver.GetLoginShellPath();

        // On a properly configured Linux system, this should return a PATH string
        // It may be null in minimal containers, but if non-null it must contain ':'
        if (path != null)
        {
            Assert.Contains(":", path);
            // Should contain at least /usr/bin or /bin
            Assert.True(
                path.Contains("/usr/bin") || path.Contains("/bin"),
                $"Extracted PATH should contain standard directories, got: {path}");
        }
    }

    [SkippableFact]
    public void GetLoginShellPath_OnLinux_IncludesLocalBinIfExists()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Linux-only test");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localBin = Path.Combine(home, ".local", "bin");
        Skip.If(!Directory.Exists(localBin), $"~/.local/bin does not exist at {localBin}");

        var path = ShellResolver.GetLoginShellPath();
        Skip.If(path == null, "GetLoginShellPath returned null");

        Assert.Contains(".local/bin", path!);
    }

    [SkippableFact]
    public void GetLoginShellPath_WhenLoginShellNeverExits_ReturnsWithinTimeout()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Linux-only test");

        // Models a login shell stopped by the tty (SIGTTIN): it never reaches EOF on
        // stdout, so the pre-fix synchronous ReadToEnd() blocked forever and the 5s
        // WaitForExit behind it was unreachable.
        var script = Path.Combine(Path.GetTempPath(), $"beagle-slow-shell-{Guid.NewGuid():N}.sh");
        File.WriteAllText(script, "#!/bin/sh\nsleep 30\n");
        File.SetUnixFileMode(script,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var originalShell = Environment.GetEnvironmentVariable("SHELL");
        try
        {
            Environment.SetEnvironmentVariable("SHELL", script);

            var call = Task.Run(() => ShellResolver.GetLoginShellPath());
            var completed = call.Wait(TimeSpan.FromSeconds(12));

            Assert.True(completed,
                "GetLoginShellPath did not return; it blocked on a shell that never produced EOF");
            Assert.Null(call.Result);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHELL", originalShell);
            try { File.Delete(script); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void GetLoginShellPath_OnWindows_ReturnsNull()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return; // Not applicable on non-Windows

        var path = ShellResolver.GetLoginShellPath();
        Assert.Null(path);
    }

    [SkippableFact]
    public void GetShellVersion_OnLinux_ReturnsBashVersion()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Linux-only test");
        Skip.If(!File.Exists("/bin/bash"), "bash not installed");

        var version = ShellResolver.GetShellVersion("/bin/bash");

        Assert.NotNull(version);
        Assert.Contains("bash", version!, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public void GetShellVersion_OnLinux_NonexistentShell_ReturnsNull()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Linux-only test");

        var version = ShellResolver.GetShellVersion("/nonexistent/shell/path");

        Assert.Null(version);
    }

    [Fact]
    public void GetShellVersion_OnWindows_ReturnsNull()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return; // Not applicable on non-Windows

        var version = ShellResolver.GetShellVersion("cmd.exe");
        Assert.Null(version);
    }

    [Fact]
    public void FindExecutableInPath_ReturnsNullForNonexistent()
    {
        var result = ShellResolver.FindExecutableInPath("nonexistent-binary-that-will-never-exist-12345");

        Assert.Null(result);
    }

    [SkippableFact]
    public void FindExecutableInPath_FindsBash()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Linux-only test");
        Skip.If(!File.Exists("/bin/bash") && !File.Exists("/usr/bin/bash"), "bash not installed");

        var result = ShellResolver.FindExecutableInPath("bash");

        Assert.NotNull(result);
        Assert.Contains("bash", result!);
    }
}
