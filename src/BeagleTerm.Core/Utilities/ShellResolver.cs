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
    /// The PATH the user's interactive login shell has (<see cref="UserShellEnvironment"/>, the one
    /// owner of that probe), waiting at most <see cref="LoginShellWait"/> for it. Null on Windows, or
    /// when the shell has not answered — the probe keeps running and a later call gets its answer.
    /// </summary>
    public static string? GetLoginShellPath() =>
        UserShellEnvironment.WaitFor(LoginShellWait)?.Path;

    /// <summary>How long <see cref="GetLoginShellPath"/> waits for the shared probe.</summary>
    internal static readonly TimeSpan LoginShellWait = TimeSpan.FromSeconds(10);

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
                FileName = LaunchDirectory.Program(shellPath),
                WorkingDirectory = LaunchDirectory.ForChildren(),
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
