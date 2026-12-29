using System.Text.RegularExpressions;

namespace BeagleTerm.Pty.Transport;

/// <summary>What a host lacks to run the session server. The wire name is the lower-case word.</summary>
public enum HostSetupKind
{
    /// <summary>A shared library the server loads is not installed.</summary>
    MissingLibrary,
    /// <summary>The host's C library is older than the server was built for.</summary>
    GlibcTooOld,
    /// <summary>The host uses musl (Alpine); the server is built for glibc.</summary>
    Musl,
    /// <summary>The host's processor cannot run the server.</summary>
    WrongArchitecture,
    /// <summary>Programs cannot be run from the user's home directory.</summary>
    NoExec,
    /// <summary>A command the deploy is written in is not installed (alone, or with libraries).</summary>
    MissingTool,
    /// <summary>The user cannot write to their home directory.</summary>
    HomeNotWritable,
    /// <summary>There is no directory the server can put its socket in.</summary>
    NoSocketDirectory,
    /// <summary>Not enough free space for the server.</summary>
    DiskFull,
    /// <summary>PowerShell remoting over SSH: the host has no PowerShell.</summary>
    PowerShellMissing,
    /// <summary>PowerShell remoting over SSH: sshd has no working <c>powershell</c> subsystem.</summary>
    SshSubsystem,
    /// <summary>PowerShell remoting over WinRM: something on the target or on this computer stops it.</summary>
    WinRm,
    /// <summary>The host is a Windows computer; the session server runs on Linux.</summary>
    WindowsHost,
    /// <summary>The host could run the session server and has none: the user is asked before it is sent there.</summary>
    FirstInstall,
    /// <summary>Mosh: the host has no <c>mosh-server</c>.</summary>
    MoshServerMissing,
    /// <summary>Mosh: the host has no UTF-8 locale, which <c>mosh-server</c> asks for.</summary>
    MoshNoUtf8Locale,
    /// <summary>Mosh: the sign-in worked, and no UDP comes through.</summary>
    MoshUdpBlocked,
}

/// <summary>
/// Why a host cannot run the session server and what its user can do about it, for showing: every word is
/// composed here from a <see cref="HostSetupKind"/> and checked tokens (a library's file name, a version, the
/// distribution's id), never from what the host printed, which stays in the log (AGENTS.md, security requirement 3).
/// </summary>
/// <param name="Reason">What is missing, as a phrase with no host in it: "libstdc++ is not installed".</param>
/// <param name="Command">The exact command for this distribution, or null when no package can fix it.</param>
/// <param name="Advice">What to do, as one sentence, when there is no command.</param>
public sealed record HostSetupProblem(HostSetupKind Kind, string Reason, string? Command, string? Advice)
{
    /// <summary>
    /// The command line of a terminal on the user's own computer that runs <see cref="Command"/> on the host,
    /// where <c>sudo</c> can ask for a password. Started only when the user presses the button that shows it.
    /// </summary>
    public IReadOnlyList<string>? Terminal { get; init; }

    /// <summary>Where <see cref="Command"/> runs when that is not the host itself ("this computer").</summary>
    public string? RunOn { get; init; }

    /// <summary>What the command opens up, for one that widens who may connect or what is trusted.</summary>
    public string? Opens { get; init; }

    /// <summary>For <see cref="HostSetupKind.WindowsHost"/>: the same computer over PowerShell remoting.</summary>
    public string? PsRemoteUri { get; init; }

    /// <summary>For Mosh: the same host over SSH, which needs nothing more there.</summary>
    public string? SshUri { get; init; }

    /// <summary>For <see cref="HostSetupKind.FirstInstall"/>: what would be sent, in the megabytes the upload counts in.</summary>
    public long? SizeMb { get; init; }

    public string Wire => Kind.ToString().ToLowerInvariant();

    /// <summary>As the window receives it, on every path (a connection's state, a failed connect, the doctor).</summary>
    public object ForClient() => new { kind = Wire, reason = Reason, command = Command, advice = Advice, terminal = Terminal, runOn = RunOn, opens = Opens, psRemoteUri = PsRemoteUri, sshUri = SshUri, sizeMb = SizeMb };

    /// <summary>The whole instruction: the reason, then the command or the advice.</summary>
    public string Sentence(string host) =>
        $"{host} needs setup: {Reason}. " +
        (Command is null ? Advice : $"Run this on {RunOn ?? host}, then try again: {Command}" + (Opens is null ? "" : $" ({Opens})"));
}

/// <summary>The distribution as <c>/etc/os-release</c> names it, reduced to tokens that are safe to show.</summary>
public sealed partial record HostOs(string? Id, IReadOnlyList<string> Like, string? VersionId)
{
    public static readonly HostOs Unknown = new(null, [], null);

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,31}$")] private static partial Regex Token();

    /// <summary>Reads <c>KEY=value</c> lines; quotes are removed and anything that is not a plain token is dropped.</summary>
    public static HostOs Parse(IEnumerable<string> lines)
    {
        string? id = null, version = null;
        IReadOnlyList<string> like = [];
        foreach (var raw in lines)
        {
            var eq = raw.IndexOf('=');
            if (eq <= 0) continue;
            var value = raw[(eq + 1)..].Trim().Trim('"', '\'').ToLowerInvariant();
            switch (raw[..eq].Trim())
            {
                case "ID": id = Safe(value); break;
                case "VERSION_ID": version = Safe(value); break;
                case "ID_LIKE":
                    like = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(v => Safe(v) is not null).ToList();
                    break;
            }
        }
        return new HostOs(id, like, version);

        static string? Safe(string v) => Token().IsMatch(v) ? v : null;
    }

    /// <summary>The package manager: the distribution's own id first, then what it says it is like.</summary>
    public PackageManager Packages
    {
        get
        {
            foreach (var name in Like.Prepend(Id ?? ""))
            {
                switch (name)
                {
                    case "debian" or "ubuntu" or "linuxmint" or "pop" or "raspbian" or "kali": return PackageManager.Apt;
                    case "amzn": return VersionId == "2" ? PackageManager.Yum : PackageManager.Dnf;
                    case "rhel" or "centos" or "ol" or "rocky" or "almalinux":
                        return VersionId is { } v && v.Split('.')[0] == "7" ? PackageManager.Yum : PackageManager.Dnf;
                    case "fedora": return PackageManager.Dnf;
                    case "suse" or "sles" or "opensuse" or "opensuse-leap" or "opensuse-tumbleweed": return PackageManager.Zypper;
                    case "alpine": return PackageManager.Apk;
                    case "arch" or "manjaro" or "endeavouros": return PackageManager.Pacman;
                }
            }
            return PackageManager.Unknown;
        }
    }
}

public enum PackageManager { Unknown, Apt, Dnf, Yum, Zypper, Apk, Pacman }

/// <summary>A command on a host, in a terminal the user sees: <c>ssh -t</c>, or <c>wsl.exe</c> for a distro.</summary>
internal static class HostTerminal
{
    internal static IReadOnlyList<string>? For(TransportConfig? config, string? command)
    {
        if (command is null) return null;
        // Says how it ended and stays readable; the window reconnects by itself once the host is ready.
        var script = $"{command} && echo && echo 'Done. BeagleTerm connects to this host again by itself.' || echo 'The command did not finish.'";
        switch (config)
        {
            case WslTransportConfig wsl:
                return wsl.Distro is { } distro
                    ? ["wsl.exe", "-d", distro, "-e", "sh", "-c", script]
                    : ["wsl.exe", "-e", "sh", "-c", script];
            case WorkspaceTransportConfig ssh:
                return Ssh(ssh) is { } to ? [.. to, script] : null;
            case PsRemoteTransportConfig { EffectiveTransport: PsRemoteTransport.Ssh } remoting:
            {
                var host = remoting.Username is { Length: > 0 } name ? $"{name}@{remoting.Hostname}" : remoting.Hostname;
                if (host.StartsWith('-')) return null;
                var argv = new List<string> { "ssh", "-t", "-p", remoting.EffectivePort.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                if (remoting.KeyFile is { Length: > 0 } key) argv.AddRange(["-i", key]);
                return [.. argv, host, script];
            }
            default:
                return null;
        }
    }

    /// <summary>The host's own login shell in a terminal of this computer: <c>ssh -t box</c>.</summary>
    internal static IReadOnlyList<string>? Plain(TransportConfig? config) =>
        config is WorkspaceTransportConfig ssh ? Ssh(ssh) : null;

    private static IReadOnlyList<string>? Ssh(WorkspaceTransportConfig ssh)
    {
        // The alias when there is one, so OpenSSH reads its proxy and other options as the user's own `ssh box` does. The
        // user, port and keys BeagleTerm connects with are said too: the address or the profile may name others than the alias.
        var to = ssh.HostAlias ?? (ssh.Username is { Length: > 0 } user ? $"{user}@{ssh.Hostname}" : ssh.Hostname);
        if (to.StartsWith('-')) return null;
        var argv = new List<string> { "ssh", "-t" };
        if (!ssh.PortIsDefaulted) argv.AddRange(["-p", ssh.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        foreach (var key in ssh.IdentityFiles ?? []) argv.AddRange(["-i", key]);
        if (ssh is { HostAlias: not null, Username.Length: > 0 }) argv.AddRange(["-l", ssh.Username]);
        return [.. argv, to];
    }
}

/// <summary>The one place that knows which package holds a library and how each distribution installs it.</summary>
internal static partial class HostSetup
{
    /// <summary>The command that installs <paramref name="packages"/>, or null where the manager is not known.</summary>
    internal static string? InstallCommand(PackageManager manager, string packages) => manager switch
    {
        // update first: a fresh image or cloud host has no package lists, and the install then finds nothing.
        PackageManager.Apt => $"sudo apt-get update && sudo apt-get install -y {packages}",
        PackageManager.Dnf => $"sudo dnf install -y {packages}",
        PackageManager.Yum => $"sudo yum install -y {packages}",
        PackageManager.Zypper => $"sudo zypper install -y {packages}",
        PackageManager.Apk => $"sudo apk add {packages}",
        PackageManager.Pacman => $"sudo pacman -S --needed --noconfirm {packages}",
        _ => null,
    };

    /// <summary>The package that holds a library, by the start of its file name; null when it is not one we know.</summary>
    internal static string? PackageFor(string library, HostOs os)
    {
        var m = os.Packages;
        if (library.StartsWith("libicu", StringComparison.Ordinal)) return m switch
        {
            PackageManager.Apt => DebianIcu(os),
            PackageManager.Apk => "icu-libs icu-data-full",
            PackageManager.Pacman => "icu",
            PackageManager.Unknown => null,
            _ => "libicu",
        };
        if (library.StartsWith("libstdc++", StringComparison.Ordinal)) return m switch
        {
            PackageManager.Apt or PackageManager.Zypper => "libstdc++6",
            PackageManager.Pacman => "gcc-libs",
            PackageManager.Unknown => null,
            _ => "libstdc++",
        };
        if (library.StartsWith("libgcc_s", StringComparison.Ordinal)) return m switch
        {
            PackageManager.Apt => "libgcc-s1",
            PackageManager.Zypper => "libgcc_s1",
            PackageManager.Pacman => "gcc-libs",
            PackageManager.Unknown => null,
            _ => "libgcc",
        };
        if (library.StartsWith("libssl", StringComparison.Ordinal) || library.StartsWith("libcrypto", StringComparison.Ordinal)) return m switch
        {
            PackageManager.Apt or PackageManager.Pacman or PackageManager.Apk => "openssl",
            PackageManager.Zypper => "libopenssl3",
            PackageManager.Unknown => null,
            _ => "openssl-libs",
        };
        if (library is "ca-certificates") return library;
        if (library is "tzdata") return m == PackageManager.Zypper ? "timezone" : library;
        return null;
    }

    // Debian and Ubuntu name the ICU package by its version, and no package without one installs only the library.
    private static string DebianIcu(HostOs os) => (os.Id, os.VersionId) switch
    {
        ("ubuntu", "20.04") => "libicu66",
        ("ubuntu", "22.04") => "libicu70",
        ("ubuntu", "24.04") => "libicu74",
        ("ubuntu", "25.04" or "25.10") => "libicu76",
        ("ubuntu", "26.04") => "libicu78",
        ("debian", "11") => "libicu67",
        ("debian", "12") => "libicu72",
        ("debian", "13") => "libicu76",
        _ => "libicu-dev",
    };

    [GeneratedRegex(@"(?:^|[\s/])(lib[A-Za-z0-9_+-]{1,40}\.so[0-9.]{0,16})(?=[:\s]|$)")] private static partial Regex Library();
    [GeneratedRegex(@"version `?(GLIBC|GLIBCXX|CXXABI)_([0-9.]{1,12})'? not found")] private static partial Regex SymbolVersion();

    /// <summary>
    /// Recognises why the server did not run from what it, the loader or the shell printed. Null for anything
    /// else: an unknown failure is reported as one, never guessed at.
    /// </summary>
    internal static HostSetupProblem? Diagnose(string? output, HostOs os)
    {
        if (string.IsNullOrEmpty(output)) return null;

        if (SymbolVersion().Match(output) is { Success: true } version)
        {
            return version.Groups[1].Value == "GLIBC"
                ? GlibcTooOld(version.Groups[2].Value, null)
                : Missing("libstdc++.so.6", "its libstdc++ is too old", os);
        }
        // musl's loader names itself; a glibc binary under musl is only "not found".
        if (output.Contains("ld-musl", StringComparison.Ordinal)
            || (os.Packages == PackageManager.Apk && (output.Contains("not found", StringComparison.Ordinal)
                || output.Contains("No such file or directory", StringComparison.Ordinal))))
            return Musl;
        if (output.Contains("Exec format error", StringComparison.OrdinalIgnoreCase)) return Architecture(null);
        if (output.Contains("error while loading shared libraries", StringComparison.Ordinal)
            || output.Contains("cannot open shared object file", StringComparison.Ordinal))
            return Library().Match(output) is { Success: true } lib ? Missing(lib.Groups[1].Value, null, os) : null;
        if (output.Contains("No usable version of libssl", StringComparison.Ordinal)) return Missing("libssl", null, os);
        if (output.Contains(Utilities.GlobalizationFallback.MissingIcuMessage, StringComparison.Ordinal)) return Missing("libicu", null, os);
        if (output.Contains("Permission denied", StringComparison.Ordinal))
            return NoExec;
        return null;
    }

    // ---- what no package fixes -------------------------------------------------------------------

    internal static HostSetupProblem GlibcTooOld(string needs, string? has) => new(HostSetupKind.GlibcTooOld,
        $"its C library (glibc{(has is null ? "" : " " + has)}) is too old: the session server needs {needs} or newer", null,
        "Upgrade the host to a newer release of its distribution; glibc cannot be updated on its own.");

    internal static readonly HostSetupProblem Musl = new(HostSetupKind.Musl,
        "it uses musl instead of glibc, and the session server is built for glibc", null,
        "Use a glibc distribution for the host (Debian, Ubuntu, Fedora). Plain SSH terminals still work there.");

    /// <param name="machine"><c>uname -m</c>; shown only when it is a plain token.</param>
    internal static HostSetupProblem Architecture(string? machine) => new(HostSetupKind.WrongArchitecture,
        machine is { Length: > 0 and <= 16 } && machine.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? $"its processor ({machine}) cannot run the session server"
            : "its processor cannot run the session server", null,
        "BeagleTerm's session server runs on 64-bit x86 Linux hosts. Plain SSH terminals still work there.");

    internal static readonly HostSetupProblem NoExec = new(HostSetupKind.NoExec,
        "programs cannot be run from its home directory (it is mounted noexec, or a policy forbids it)", null,
        "Allow programs to run from the home directory on that host.");

    internal static readonly HostSetupProblem HomeNotWritable = new(HostSetupKind.HomeNotWritable,
        "your home directory there cannot be written to", null,
        "Make the home directory exist and be writable for the user you connect as.");

    internal static readonly HostSetupProblem NoSocketDirectory = new(HostSetupKind.NoSocketDirectory,
        "there is no directory the session server can put its socket in", null,
        "Make /tmp writable on that host, or name a writable directory as `runtime` in ~/.config/beagleterm/paths.conf there.");

    /// <summary>
    /// A Windows computer: what works there instead. Its shells are also reachable, with a session server, through a
    /// WSL distro of it that runs an SSH server of its own (docs/features/windows-shells.md).
    /// </summary>
    internal static HostSetupProblem Windows(TransportConfig? config) => new(HostSetupKind.WindowsHost,
        "it is a Windows computer, and the session server runs on Linux", null,
        "Open a plain SSH terminal or use PowerShell remoting. For terminals that survive a disconnect, connect to a WSL distro on that computer that runs its own SSH server.")
    {
        Terminal = HostTerminal.Plain(config),
        PsRemoteUri = config is WorkspaceTransportConfig ssh
            ? $"psremote://{(string.IsNullOrEmpty(ssh.Username) ? "" : Uri.EscapeDataString(ssh.Username) + "@")}{(ssh.Hostname.Contains(':') ? $"[{ssh.Hostname}]" : ssh.Hostname)}"
            : null,
    };

    /// <summary>
    /// Nothing is wrong with the host: BeagleTerm has not been there. The window shows its own card for this kind;
    /// these words are for the places that show any problem as text (the phone, a log, a command line).
    /// </summary>
    internal static HostSetupProblem FirstInstall(TransportConfig? config, long? sizeMb) => new(HostSetupKind.FirstInstall,
        "BeagleTerm's helper is not installed", null, "Decide at your computer whether to install it or use plain SSH.")
    {
        Terminal = HostTerminal.Plain(config),
        SizeMb = sizeMb,
    };

    internal static HostSetupProblem DiskFull(string shortfall) => new(HostSetupKind.DiskFull, shortfall, null,
        "Free some space on that host.");

    // ---- what one command fixes --------------------------------------------------------------------

    /// <summary>Everything missing in one sentence and one command, or null when nothing is.</summary>
    internal static HostSetupProblem? Missing(IReadOnlyList<string> tools, IReadOnlyList<string> libraries, HostOs os)
    {
        if (tools.Count + libraries.Count == 0) return null;
        var names = tools.Concat(libraries).ToList();
        var packages = tools.Select(ToolPackage).Concat(libraries.Select(l => PackageFor(l, os))).Distinct().ToList();
        var list = names.Count == 1 ? names[0] : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";
        return new HostSetupProblem(
            libraries.Count > 0 ? HostSetupKind.MissingLibrary : HostSetupKind.MissingTool,
            names.Count == 1 ? $"{list} is not installed" : $"{list} are not installed",
            packages.Contains(null) ? null : InstallCommand(os.Packages, string.Join(' ', packages)),
            $"Install {list} with the host's package manager.");
    }

    private static string? ToolPackage(string tool) => tool switch
    {
        "tar" or "gzip" or "sed" or "grep" => tool,
        _ => "coreutils",
    };

    private static HostSetupProblem Missing(string library, string? reason, HostOs os)
    {
        var package = PackageFor(library, os);
        var name = library.Split(".so")[0];
        return new HostSetupProblem(HostSetupKind.MissingLibrary, reason ?? $"{name} is not installed",
            package is null ? null : InstallCommand(os.Packages, package),
            $"Install {name} with the host's package manager.");
    }
}
