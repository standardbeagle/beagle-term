using System.Runtime.InteropServices;

namespace BeagleTerm.Utilities;

/// <summary>
/// Resolves the platform default shell executable.
/// </summary>
public static class ShellResolver
{
    public static string GetDefaultShell()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // Prefer PowerShell Core if available, fall back to Windows PowerShell, then cmd
            var pwshPath = FindExecutableInPath("pwsh.exe");
            if (pwshPath != null) return pwshPath;

            var powershellPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(powershellPath)) return powershellPath;

            return "cmd.exe";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            // macOS defaults to zsh since Catalina
            if (File.Exists("/bin/zsh")) return "/bin/zsh";
            if (File.Exists("/bin/bash")) return "/bin/bash";
            return "/bin/sh";
        }
        else
        {
            // Linux - check SHELL environment variable first
            var shell = Environment.GetEnvironmentVariable("SHELL");
            if (!string.IsNullOrEmpty(shell) && File.Exists(shell)) return shell;

            // Fall back to common shells
            if (File.Exists("/bin/bash")) return "/bin/bash";
            if (File.Exists("/bin/zsh")) return "/bin/zsh";
            return "/bin/sh";
        }
    }

    /// <summary>
    /// Returns the current system+user PATH from the registry (Windows only).
    /// On Unix, returns null — use <see cref="GetLoginShellPath"/> for user-session PATH.
    /// </summary>
    public static string? GetCurrentPath()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return GetCurrentPathWindows();

        // Unix: don't spawn shells in Core — callers use GetLoginShellPath() when needed
        return null;
    }

    /// <summary>
    /// Spawns the user's login shell in interactive mode to resolve the fully-initialized PATH.
    /// Uses -lic (login + interactive) so both .profile and .bashrc/.zshrc are sourced.
    /// Returns null on Windows, on error, or when the shell is killed at <see cref="LoginShellTimeout"/>.
    /// </summary>
    /// <remarks>
    /// Stdin is redirected to a closed pipe rather than inherited. An interactive shell in a background
    /// process group that reads the controlling tty is stopped by the kernel (SIGTTIN), so it never
    /// reaches EOF — the reason this method used to hang forever. Reading is bounded by
    /// <see cref="ProcessRunner.RunCappedAsync"/>, which kills the process tree at the deadline, so a
    /// shell that is stopped (or otherwise never exits) cannot block a session open. Callers treat null
    /// as "no extracted PATH" and keep the process's current PATH.
    /// </remarks>
    public static string? GetLoginShellPath()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return null;

        try
        {
            var shell = Environment.GetEnvironmentVariable("SHELL") ?? "/bin/sh";
            var result = ProcessRunner.RunCappedAsync(
                shell,
                new[] { "-lic", "echo $PATH" },
                CancellationToken.None,
                new ProcessRunner.Options
                {
                    Timeout = LoginShellTimeout,
                    NullStandardInput = true,
                }).GetAwaiter().GetResult();

            if (result.TimedOut) return null;

            var output = result.Stdout.Trim();
            if (string.IsNullOrEmpty(output)) return null;

            // Take last line — interactive shells may emit prompt/motd noise before echo
            var lastLine = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            return string.IsNullOrEmpty(lastLine) ? null : lastLine;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Deadline for the login-shell PATH probe. A shell that outlives it is killed and the probe gives up.
    /// </summary>
    internal static readonly TimeSpan LoginShellTimeout = TimeSpan.FromSeconds(5);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? GetCurrentPathWindows()
    {
        try
        {
            // Read directly from registry — always current, even if the process
            // was launched before the user installed new tools.
            using var machineKey = Microsoft.Win32.Registry.LocalMachine
                .OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment");
            using var userKey = Microsoft.Win32.Registry.CurrentUser
                .OpenSubKey(@"Environment");

            var machinePath = machineKey?.GetValue("Path", "",
                Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? "";
            var userPath = userKey?.GetValue("Path", "",
                Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? "";

            // Expand %VAR% references (e.g. %USERPROFILE%, %SystemRoot%)
            machinePath = Environment.ExpandEnvironmentVariables(machinePath);
            userPath = Environment.ExpandEnvironmentVariables(userPath);

            if (string.IsNullOrEmpty(machinePath) && string.IsNullOrEmpty(userPath))
                return null;

            // Windows convention: user PATH comes first
            return string.IsNullOrEmpty(userPath) ? machinePath
                : string.IsNullOrEmpty(machinePath) ? userPath
                : $"{userPath};{machinePath}";
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Runs the shell with --version and extracts a version string.
    /// Returns null on Windows or on error.
    /// </summary>
    public static string? GetShellVersion(string shellPath)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return null;

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = shellPath,
                ArgumentList = { "--version" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return null;

            var output = BoundedProcessOutput.ReadStdoutOrKill(proc, TimeSpan.FromSeconds(3))?.Trim();

            if (string.IsNullOrEmpty(output)) return null;

            // First line typically contains version info
            var firstLine = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            return string.IsNullOrEmpty(firstLine) ? null : firstLine;
        }
        catch
        {
            return null;
        }
    }

    internal static string? FindExecutableInPath(string executable)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;

        var separator = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ';' : ':';
        var paths = pathEnv.Split(separator, StringSplitOptions.RemoveEmptyEntries);

        foreach (var path in paths)
        {
            var fullPath = Path.Combine(path, executable);
            if (File.Exists(fullPath)) return fullPath;
        }

        return null;
    }
}
