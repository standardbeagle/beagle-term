using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// "Set up key login": the key it makes is one OpenSSH reads, it never replaces a key, and the
/// host-side line only ever appends the one key, once.
/// </summary>
public sealed class SshLoginKeyTests : IDisposable
{
    private readonly TestTempDir _dirTmp = TestTempDir.Create("login-key-tests");
    private string _dir => _dirTmp.Path;

    public void Dispose()
    {
        _dirTmp.Dispose();
    }

    private string KeyPath => Path.Combine(_dir, "ssh", "id_ed25519");

    [Fact]
    public void ACreatedKeyIsOneOpenSshReads_AndOnlyItsOwnerCan()
    {
        var line = SshLoginKey.Create(KeyPath, "me@box");
        Assert.Matches("^ssh-ed25519 [A-Za-z0-9+/=]+ me@box$", line);
        Assert.Equal(line, SshLoginKey.ReadPublicKey(KeyPath));
        Assert.StartsWith("-----BEGIN OPENSSH PRIVATE KEY-----\n", File.ReadAllText(KeyPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(KeyPath)!, "*.tmp"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(KeyPath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(KeyPath)!));
        }

        // OpenSSH itself derives the same public key from the private file.
        if (Which("ssh-keygen") is { } keygen)
        {
            var derived = Run(keygen, "-y", "-f", KeyPath);
            Assert.Equal(line.Split(' ')[1], derived.Trim().Split(' ')[1]);
            var fingerprint = Run(keygen, "-lf", KeyPath + ".pub");
            Assert.Contains(SshLoginKey.Fingerprint(line), fingerprint);
        }
    }

    [Fact]
    public void AnExistingKeyIsNeverReplaced()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(KeyPath)!);
        File.WriteAllText(KeyPath + ".pub", "theirs");
        Assert.Throws<InvalidOperationException>(() => SshLoginKey.Create(KeyPath, "me@box"));
        Assert.Equal("theirs", File.ReadAllText(KeyPath + ".pub"));
        Assert.False(File.Exists(KeyPath));
    }

    [Fact]
    public void TheDoctorOffersOneStepAtATime()
    {
        var config = new WorkspaceTransportConfig { Hostname = "box.lan", Username = "me", Port = 22 };
        var create = ConnectionDoctor.KeyLoginStep(config, KeyPath);
        Assert.Equal(ConnectionDoctor.CreateLoginKeyAction, create!.Value.Action);
        Assert.Contains("step 1 of 2", create.Value.Fix);
        Assert.Contains("Nothing is sent to the host", create.Value.Fix);

        var line = SshLoginKey.Create(KeyPath, "me@box");
        var install = ConnectionDoctor.KeyLoginStep(config, KeyPath);
        Assert.Equal(ConnectionDoctor.InstallLoginKeyAction + SshLoginKey.Fingerprint(line), install!.Value.Action);
        Assert.Contains("me@box.lan's ~/.ssh/authorized_keys", install.Value.Fix);

        // A key that is there but not one this can read is the person's: nothing is offered for it.
        File.WriteAllText(KeyPath + ".pub", "ssh-rsa AAAA not-ed25519");
        Assert.Null(ConnectionDoctor.KeyLoginStep(config, KeyPath));
    }

    [Fact]
    public void TheHostScriptAppendsTheKeyOnce_AndKeepsWhatWasThere()
    {
        if (OperatingSystem.IsWindows() || Which("sh") is not { } sh) return;
        var home = Path.Combine(_dir, "home");
        Directory.CreateDirectory(Path.Combine(home, ".ssh"));
        var keys = Path.Combine(home, ".ssh", "authorized_keys");
        File.WriteAllText(keys, "ssh-ed25519 AAAAexisting someone"); // no trailing newline
        File.SetUnixFileMode(keys, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

        var line = SshLoginKey.Create(KeyPath, "me@box");
        var script = SshLoginKey.InstallScript(line);
        Assert.Equal("ADDED", RunIn(sh, home, script).Trim());
        Assert.Equal("PRESENT", RunIn(sh, home, script).Trim());

        Assert.Equal(["ssh-ed25519 AAAAexisting someone", line], File.ReadAllLines(keys));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(keys));

        // A home with no ~/.ssh gets one only it can read.
        var fresh = Path.Combine(_dir, "fresh");
        Directory.CreateDirectory(fresh);
        Assert.Equal("ADDED", RunIn(sh, fresh, script).Trim());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.Combine(fresh, ".ssh")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(Path.Combine(fresh, ".ssh", "authorized_keys")));
    }

    [Theory]
    [InlineData("ssh-ed25519 AAAA' ; rm -rf ~ ; echo '")]
    [InlineData("ssh-rsa AAAAB3 me@box")]
    [InlineData("ssh-ed25519 AAAA me@box\nssh-ed25519 BBBB other")]
    public void TheHostScriptRefusesAnythingButOneKeyLine(string line)
        => Assert.Throws<ArgumentException>(() => SshLoginKey.InstallScript(line));

    private static string? Which(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(file)) { WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "process did not exit");
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
        return stdout.Result;
    }

    private static string RunIn(string sh, string home, string script)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(sh)) { WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        psi.Environment["HOME"] = home;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "process did not exit");
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
        return stdout.Result;
    }
}
