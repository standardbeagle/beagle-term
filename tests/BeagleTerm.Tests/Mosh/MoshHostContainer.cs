using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using BeagleTerm.Mosh;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Mosh;

/// <summary>
/// A container with a distribution's own mosh-server (tests/playwright/fixtures/ssh/Dockerfile.mosh), one per test class. It is
/// reached at its own address, so nothing is published on this machine. It ends by itself after ten minutes.
/// </summary>
public sealed class MoshHostContainer : IDisposable
{
    private static readonly TimeSpan CommandLimit = TimeSpan.FromMinutes(3);
    private string? _name;

    /// <summary>Why the tests can't run here; null when they can.</summary>
    public string? Unavailable { get; }
    public IPAddress Address { get; } = IPAddress.None;

    public MoshHostContainer()
    {
        if (!OperatingSystem.IsLinux()) { Unavailable = "runs Linux containers from a Linux host"; return; }
        if (Run("docker", "version").Exit != 0) { Unavailable = "docker is not usable here"; return; }
        var built = Run("docker", "build", "-q", "-t", "bt-mosh-host", "-f", Path.Combine(Fixtures, "Dockerfile.mosh"), Fixtures);
        Assert.True(built.Exit == 0, built.Output);
        _name = "bt-mosh-host-" + Guid.NewGuid().ToString("N");
        var run = Run("docker", "run", "-d", "--name", _name, "--rm", "--init", "--label", "owner=beagleterm-tests",
            "--memory", "512m", "--entrypoint", "sh", "bt-mosh-host", "-c", "/usr/sbin/sshd; sleep 600");
        Assert.True(run.Exit == 0, run.Output);
        Address = IPAddress.Parse(Run("docker", "inspect", "-f",
            "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", _name).Output.Trim());
    }

    public static string Fixtures
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
            return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("repository root not found"),
                "tests", "playwright", "fixtures", "ssh");
        }
    }

    /// <summary>Starts a mosh-server there as the test user, running <paramref name="program"/>.</summary>
    internal (IPEndPoint Host, byte[] Key) StartServer(params string[] program)
    {
        var (exit, output) = Run("docker", ["exec", "-u", "testuser", "-w", "/home/testuser", "-e", "LANG=C.UTF-8", "-e", "HOME=/home/testuser",
            _name!, "mosh-server", "new", "-i", "0.0.0.0", "-c", "256", "--", .. program]);
        var banner = Regex.Match(output, @"^MOSH CONNECT (\d+) (\S+)\s*$", RegexOptions.Multiline);
        var key = new byte[16];
        Assert.True(exit == 0 && banner.Success && MoshSealer.TryReadKey(banner.Groups[2].Value, key), $"mosh-server exit {exit}");
        return (new IPEndPoint(Address, int.Parse(banner.Groups[1].Value)), key);
    }

    /// <summary>What <see cref="MoshServerLaunch.Script"/> answers there, as over SSH: as the test user, without a terminal or a locale.</summary>
    internal (MoshServerEndpoint? Endpoint, BeagleTerm.Pty.Transport.HostSetupProblem? Problem) Launch(string? line = null)
    {
        var (_, output) = Run("docker", "exec", "-u", "testuser", "-w", "/home/testuser", "-e", "HOME=/home/testuser", "-e", "SHELL=/bin/bash",
            "-e", $"SSH_CONNECTION=192.0.2.1 50000 {Address} 22", _name!, "sh", "-c", MoshServerLaunch.Script(line));
        return MoshServerLaunch.Read(System.Text.Encoding.UTF8.GetBytes(output), "workspace://testuser@host");
    }

    /// <summary>Runs a command there as root.</summary>
    public (int Exit, string Output) Sh(string command) => Run("docker", "exec", _name!, "sh", "-c", command);

    public void Dispose()
    {
        if (_name is not null) Run("docker", "rm", "-f", _name);
        _name = null;
    }

    private static (int Exit, string Output) Run(string program, params string[] args)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(program))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process process;
        try { process = Process.Start(psi)!; }
        catch (System.ComponentModel.Win32Exception ex) { return (127, ex.Message); }
        using (process)
        {
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync();
            var text = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(CommandLimit)) { process.Kill(); return (124, $"{program} did not finish"); }
            return (process.ExitCode, text.WaitAsync(CommandLimit).GetAwaiter().GetResult() + error.WaitAsync(CommandLimit).GetAwaiter().GetResult());
        }
    }
}
