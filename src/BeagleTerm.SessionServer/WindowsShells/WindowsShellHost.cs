using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.WindowsShells;

/// <summary>One shell a picker can offer, or why it cannot.</summary>
internal sealed record WindowsShellOffer(string Command, string Name, string Title, WindowsUnavailable? Unavailable);

/// <summary>This distro's Windows side: the computer, whose shells they would be, and each shell.</summary>
/// <param name="IsWsl">False off WSL: there is no Windows side and nothing to offer or explain.</param>
internal sealed record WindowsShellListing(
    bool IsWsl, string? Computer, string? User, bool? Elevated, WindowsUnavailable? Unavailable,
    IReadOnlyList<WindowsShellOffer> Shells)
{
    public static readonly WindowsShellListing NotWsl = new(false, null, null, null, null, []);
}

/// <summary>A resolved start: what the PTY runs, where, and what the terminal is called.</summary>
internal sealed record WindowsShellLaunch(string Executable, string[] Args, string Cwd, string Title, string? InteropSocket);

/// <summary>
/// Windows shells on a WSL host, through WSL interop (docs/features/windows-shells.md). The daemon of the
/// distro owns every part of it: whether interop works here, where the programs are, whose shell it would
/// be, and the folder it opens in. Clients show the answer and send back one of its command names.
///
/// <para>
/// <b>Always through the distro init's interop socket</b> (<c>/run/WSL/1_interop</c>), never one inherited.
/// Each <c>wsl.exe</c> has a socket of its own, and a Windows program started through it ends when that
/// <c>wsl.exe</c> does — measured: closing the window killed the shell. Init's lasts as long as the distro.
/// It also makes the identity below the identity of the shell: the check and the start use one socket.
/// </para>
/// <para>
/// <b>An administrator's shell is refused.</b> Interop runs a program as whoever started the distro, and a
/// WSL started from a scheduled task "with highest privileges" gives every Windows program full
/// administrator rights, with no prompt. Nobody choosing "PowerShell 7" asked for that. Checked on every
/// start, not once: the next start of WSL can have a different answer. An identity that cannot be read is
/// refused too.
/// </para>
/// </summary>
internal sealed partial class WindowsShellHost
{
    /// <summary>Where this host is read from; a test points it at fakes.</summary>
    internal sealed record Roots(string OsRelease, string BinfmtMisc, string Mounts, string InitInterop)
    {
        public static readonly Roots System = new(
            "/proc/sys/kernel/osrelease", "/proc/sys/fs/binfmt_misc", "/proc/mounts", "/run/WSL/1_interop");
    }

    /// <summary>The longest the Windows side may take to say who and where it is.</summary>
    internal TimeSpan ProbeBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>E2E only (the boxes' WSL is started elevated): the same switch that gives test shells no profile.</summary>
    internal Func<bool> AllowElevated { get; init; } = () => MinimalShellPolicy.Enabled;

    private const int MaxProbeBytes = 256 * 1024;
    private const int MaxRootEntries = 200;

    private readonly Roots _roots;

    public WindowsShellHost(Roots? roots = null) => _roots = roots ?? Roots.System;

    /// <summary>This daemon's host.</summary>
    public static WindowsShellHost Current { get; } = new();

    internal static readonly WindowsUnavailable Elevated = new("windows-elevated",
        "WSL on this computer was started as administrator, so a Windows shell opened through it would have full administrator rights. BeagleTerm does not open one.",
        "Start WSL from a normal window or a task without \"Run with highest privileges\". It must be fully stopped first (wsl --shutdown ends everything running in it).");

    private static readonly WindowsUnavailable UnknownIdentity = new("windows-identity-unknown",
        "Windows did not say which rights a shell opened through WSL would have, so BeagleTerm did not open one.",
        "Try again; if it keeps happening, check that whoami.exe is allowed to run.");

    private sealed record Found(WindowsDrives Drives, string SystemRoot, IReadOnlyDictionary<string, string> Env, bool? Elevated);

    /// <summary>What this host offers now. Never cached: WSL can be restarted under another identity.</summary>
    public async Task<WindowsShellListing> ListAsync(CancellationToken ct)
    {
        if (!IsWsl()) return WindowsShellListing.NotWsl;
        var (found, why) = await ProbeAsync(ct).ConfigureAwait(false);
        if (found is null) return new WindowsShellListing(true, null, null, null, why, []);
        var computer = found.Env.GetValueOrDefault("COMPUTERNAME");
        var elevated = found.Elevated == true;
        var rights = RightsProblem(found);
        return new WindowsShellListing(true, computer, found.Env.GetValueOrDefault("USERNAME"), found.Elevated, rights,
            [.. WindowsShellCommand.All.Select(s => new WindowsShellOffer(s.Command, s.Name,
                WindowsShellCommand.TitleOf(s.Command, computer, elevated)!, rights ?? Locate(s.Command, found).Why))]);
    }

    /// <summary>The start of one shell, or <see cref="WindowsShellUnavailableException"/> saying why not.</summary>
    public async Task<WindowsShellLaunch> ResolveAsync(string command, string[]? args, string cwd, CancellationToken ct)
    {
        WindowsShellUnavailableException No(WindowsUnavailable why) => new(command, why);

        if (WindowsShellCommand.NameOf(command) is null)
            throw No(new("windows-unknown-shell", $"There is no such Windows shell. Known ones: {string.Join(", ", WindowsShellCommand.All.Select(s => s.Command))}."));
        if (!IsWsl())
            throw No(new("windows-not-wsl", "This host is not a WSL distro, so it has no Windows shells."));
        var (found, why) = await ProbeAsync(ct).ConfigureAwait(false);
        if (found is null) throw No(why!);
        if (RightsProblem(found) is { } rights) throw No(rights);
        var (executable, missing) = Locate(command, found);
        if (executable is null) throw No(missing!);

        string[] argv = command.ToLowerInvariant() switch
        {
            WindowsShellCommand.Cmd => args ?? [],
            // The user's own installed module, loaded for this shell only: no profile is written, and Windows'
            // execution policy decides as for any module. The copy in this distro is not used: RemoteSigned
            // reads \\wsl.localhost as a remote location and refuses its unsigned script files.
            WindowsShellCommand.PsBash when args is not { Length: > 0 } =>
                ["-NoLogo", "-NoExit", "-Command", "Import-Module PsBash -DisableNameChecking"],
            _ => ["-NoLogo", .. args ?? []],
        };
        var folder = await FolderForAsync(command, cwd, found, ct).ConfigureAwait(false);
        return new WindowsShellLaunch(executable, argv, folder,
            WindowsShellCommand.TitleOf(command, found.Env.GetValueOrDefault("COMPUTERNAME"), found.Elevated == true)!, InteropSocket());
    }

    /// <summary>The WSLENV entry that stands for none: a variable nothing sets, which interop passes over.</summary>
    internal const string NothingCrosses = "BEAGLE_NOTHING_CROSSES";

    /// <summary>
    /// What the child's environment may carry into Windows. Interop passes a Linux variable on only when
    /// <c>WSLENV</c> names it, so that list is the whole boundary: an entry stays only while it names a
    /// variable this daemon itself was started with, unchanged. Whatever was set for this terminal — its
    /// process token, a stored secret, anything BeagleTerm's own — never crosses, even when the user's
    /// <c>WSLENV</c> happens to name it.
    /// </summary>
    internal static void ApplyEnvironment(IDictionary<string, string> env, string? interopSocket,
        Func<string, string?>? inherited = null)
    {
        inherited ??= Environment.GetEnvironmentVariable;
        var kept = (env.TryGetValue("WSLENV", out var list) ? list : "")
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Where(entry =>
            {
                var name = entry.Split('/', 2)[0];
                return !name.StartsWith("BEAGLE", StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith("PROGRAM_QUESTION", StringComparison.OrdinalIgnoreCase)
                    && name != Osc7577.TokenEnvVar
                    && env.TryGetValue(name, out var value) && value == inherited(name);
            });
        // Never removed and never empty: the PTY layer lays this over the daemon's own environment and drops an
        // empty value, so either one would hand the child the daemon's whole list.
        env["WSLENV"] = string.Join(':', kept.DefaultIfEmpty(NothingCrosses));
        if (interopSocket is not null) env["WSL_INTEROP"] = interopSocket;
    }

    private bool IsWsl()
    {
        try { return OperatingSystem.IsLinux() && File.ReadAllText(_roots.OsRelease).Contains("microsoft", StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private string? InteropSocket() => File.Exists(_roots.InitInterop) ? _roots.InitInterop : null;

    /// <summary>The kernel's registration for Windows programs; a distro with interop off, or one whose systemd-binfmt dropped it, has none.</summary>
    private bool InteropOn()
    {
        try
        {
            return Directory.EnumerateFiles(_roots.BinfmtMisc, "WSLInterop*")
                .Any(f => File.ReadLines(f).FirstOrDefault()?.Trim() == "enabled");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private WindowsUnavailable? RightsProblem(Found found) => found.Elevated switch
    {
        false => null,
        true => AllowElevated() ? null : Elevated,
        null => UnknownIdentity,
    };

    private async Task<(Found? Found, WindowsUnavailable? Why)> ProbeAsync(CancellationToken ct)
    {
        if (!InteropOn())
            return (null, new("windows-interop-off", "WSL interop is off in this distro, so it cannot run Windows programs.",
                "In /etc/wsl.conf set enabled=true under [interop], then restart WSL."));

        WindowsDrives drives;
        try { drives = WindowsDrives.Parse(await File.ReadAllTextAsync(_roots.Mounts, ct).ConfigureAwait(false)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { drives = WindowsDrives.Parse(""); }
        if (drives.All.Count == 0)
            return (null, new("windows-no-drive", "No Windows drive is mounted in this distro, so its Windows programs cannot be found.",
                "In /etc/wsl.conf set enabled=true under [automount], then restart WSL; or mount it now with: sudo mount -t drvfs C: /mnt/c"));

        if (SystemRootOf(drives) is not { } root)
            return (null, new("windows-no-system", "None of the Windows drives mounted in this distro holds Windows itself.",
                "Mount the drive Windows is installed on, for example: sudo mount -t drvfs C: /mnt/c"));

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ProbeBudget);
        try
        {
            // `set` under /u answers in UTF-16, so a name outside the OEM code page survives.
            var set = RunAsync(root, "cmd.exe", ["/d", "/u", "/c", "set"], Encoding.Unicode, budget.Token);
            var groups = RunAsync(root, "whoami.exe", ["/groups", "/fo", "csv", "/nh"], Encoding.Latin1, budget.Token);
            var env = ParseSet((await set.ConfigureAwait(false)).Output);
            var rights = IntegrityOf((await groups.ConfigureAwait(false)).Output);
            if (env.ContainsKey("SystemRoot")) return (new Found(drives, root, env, rights), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, new("windows-no-answer", "Windows did not answer through WSL interop in time.",
                "Try again; if it keeps happening, restart WSL."));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ServerLog.Log($"windows shells: probe failed: {ex.GetType().Name}: {ex.Message}");
        }
        return (null, new("windows-blocked", "A Windows program could not be started through WSL interop.",
            "It may be blocked by this computer's application control policy; your administrator can say."));
    }

    /// <summary>The mounted folder Windows is installed in: <c>\Windows</c> first, else any top-level folder with a System32.</summary>
    private static string? SystemRootOf(WindowsDrives drives)
    {
        static bool Holds(string dir) => File.Exists(Path.Combine(dir, "System32", "cmd.exe"));
        foreach (var drive in drives.All)
            if (Path.Combine(drive.MountPoint, "Windows") is var usual && Holds(usual)) return usual;
        foreach (var drive in drives.All)
        {
            try
            {
                if (Directory.EnumerateDirectories(drive.MountPoint).Take(MaxRootEntries).FirstOrDefault(Holds) is { } other) return other;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* an unreadable or unplugged drive */ }
        }
        return null;
    }

    private static (string? Path, WindowsUnavailable? Why) Locate(string command, Found f)
    {
        switch (command.ToLowerInvariant())
        {
            case WindowsShellCommand.Cmd:
                return (Path.Combine(f.SystemRoot, "System32", "cmd.exe"), null);
            case WindowsShellCommand.WindowsPowerShell:
                var ps = Path.Combine(f.SystemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
                return File.Exists(ps) ? (ps, null) : (null, new("windows-not-installed", "Windows PowerShell 5.1 is not on this computer."));
            case WindowsShellCommand.PsBash:
                if (PwshOf(f) is not { } host) return (null, NoPwsh);
                return HasPsBashModule(f) ? (host, null) : (null, new("windows-no-ps-bash",
                    "The PsBash module is not installed in Windows.", "In PowerShell 7 on Windows run: Install-Module PsBash"));
            default:
                return PwshOf(f) is { } pwsh ? (pwsh, null) : (null, NoPwsh);
        }
    }

    private static readonly WindowsUnavailable NoPwsh = new("windows-not-installed",
        "PowerShell 7 is not installed in Windows.", "In Windows run: winget install Microsoft.PowerShell");

    private static string? PwshOf(Found f)
    {
        foreach (var variable in new[] { "ProgramW6432", "ProgramFiles" })
        {
            if (f.Drives.ToLinux(f.Env.GetValueOrDefault(variable)) is not { } programs) continue;
            try
            {
                var newest = Directory.EnumerateDirectories(Path.Combine(programs, "PowerShell"))
                    .Select(d => (Exe: Path.Combine(d, "pwsh.exe"), Version: int.TryParse(Path.GetFileName(d), out var v) ? v : -1))
                    .Where(d => File.Exists(d.Exe)).OrderByDescending(d => d.Version).FirstOrDefault().Exe;
                if (newest is not null) return newest;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not installed there */ }
        }
        // The Store package's alias.
        return f.Drives.ToLinux(f.Env.GetValueOrDefault("LOCALAPPDATA")) is { } local
            && Path.Combine(local, "Microsoft", "WindowsApps", "pwsh.exe") is var alias && File.Exists(alias) ? alias : null;
    }

    private static bool HasPsBashModule(Found f)
    {
        var bases = new List<string?> { f.Drives.ToLinux(f.Env.GetValueOrDefault("ProgramW6432") ?? f.Env.GetValueOrDefault("ProgramFiles")) };
        foreach (var variable in new[] { "USERPROFILE", "OneDrive", "OneDriveCommercial" })
            if (f.Drives.ToLinux(f.Env.GetValueOrDefault(variable)) is { } home) bases.Add(Path.Combine(home, "Documents"));
        return bases.Any(b => b is not null && Directory.Exists(Path.Combine(b, "PowerShell", "Modules", "PsBash")));
    }

    /// <summary>
    /// The folder the shell starts in, as a Linux path: interop gives the program the Windows spelling —
    /// <c>C:\…</c> on a drive, <c>\\wsl.localhost\&lt;distro&gt;\…</c> elsewhere. cmd cannot have a UNC
    /// current directory (it says so and lands in C:\Windows), so it opens in the user's profile folder.
    /// So does every shell where Windows cannot reach the Linux folder: interop then starts nothing at all
    /// ("Invalid argument", measured for a distro started by a scheduled task), so it is tried first.
    /// </summary>
    private async Task<string> FolderForAsync(string command, string cwd, Found f, CancellationToken ct)
    {
        if (Directory.Exists(cwd))
        {
            if (f.Drives.ToDrivePath(cwd) is not null) return cwd;
            if (!string.Equals(command, WindowsShellCommand.Cmd, StringComparison.OrdinalIgnoreCase)
                && await StartsInAsync(cwd, f, ct).ConfigureAwait(false)) return cwd;
        }
        return f.Drives.ToLinux(f.Env.GetValueOrDefault("USERPROFILE")) is { } home && Directory.Exists(home) ? home : f.SystemRoot;
    }

    /// <summary>Whether Windows can start a program in a folder of this distro: the smallest one is started there.</summary>
    private async Task<bool> StartsInAsync(string folder, Found f, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ProbeBudget);
        try
        {
            if ((await RunAsync(f.SystemRoot, "cmd.exe", ["/d", "/c", "exit 0"], Encoding.Latin1, budget.Token, folder).ConfigureAwait(false)).ExitCode == 0)
                return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException) { /* not there, then */ }
        ServerLog.Log("windows shells: Windows cannot start a program in this distro's folders; using the profile folder");
        return false;
    }

    internal static IReadOnlyDictionary<string, string> ParseSet(string output)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in output.TrimStart('\uFEFF').Split('\n'))
            if (line.IndexOf('=') is var eq and > 0) env[line[..eq]] = line[(eq + 1)..].TrimEnd('\r');
        return env;
    }

    /// <summary>Whether the mandatory label is High or above (S-1-16-12288); null when there is none to read.</summary>
    internal static bool? IntegrityOf(string groups) =>
        MandatoryLabel().Match(groups) is { Success: true } m && long.TryParse(m.Groups[1].Value, out var rid) ? rid >= 12288 : null;

    [GeneratedRegex(@"\bS-1-16-(\d+)\b")]
    private static partial Regex MandatoryLabel();

    /// <summary>Runs one System32 program through init's socket, with an environment that names nothing of ours.</summary>
    private async Task<(string Output, int ExitCode)> RunAsync(string systemRoot, string program, string[] args, Encoding encoding,
        CancellationToken ct, string? folder = null)
    {
        var start = new ProcessStartInfo(Path.Combine(systemRoot, "System32", program), args)
        {
            WorkingDirectory = folder ?? systemRoot, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardInput = true, RedirectStandardError = true,
        };
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        if (InteropSocket() is { } socket) start.Environment["WSL_INTEROP"] = socket;
        using var process = Process.Start(start) ?? throw new InvalidOperationException(program + " did not start");
        process.StandardInput.Close();
        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int n;
            while ((n = await process.StandardOutput.BaseStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if (output.Length + n > MaxProbeBytes) throw new InvalidOperationException(program + " wrote too much");
                output.Write(buffer, 0, n);
            }
            await errors.ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return (encoding.GetString(output.GetBuffer(), 0, (int)output.Length), process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* ended meanwhile */ }
        }
    }
}
