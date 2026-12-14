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
    public string Wire => Kind.ToString().ToLowerInvariant();

    /// <summary>The whole instruction: the reason, then the command or the advice.</summary>
    public string Sentence(string host) =>
        $"{host} needs setup: {Reason}. " +
        (Command is null ? Advice : $"Run this on {host}, then try again: {Command}");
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
                ? new HostSetupProblem(HostSetupKind.GlibcTooOld,
                    $"its C library (glibc) is too old: the session server needs {version.Groups[2].Value} or newer", null,
                    "Upgrade the host to a newer release of its distribution; glibc cannot be updated on its own.")
                : Missing("libstdc++.so.6", "its libstdc++ is too old", os);
        }
        // musl's loader names glibc's own symbols or its missing loader; a glibc binary under musl is only "not found".
        if (output.Contains("ld-musl", StringComparison.Ordinal)
            || (os.Packages == PackageManager.Apk && (output.Contains("not found", StringComparison.Ordinal)
                || output.Contains("No such file or directory", StringComparison.Ordinal))))
            return new HostSetupProblem(HostSetupKind.Musl,
                "it uses musl instead of glibc, and the session server is built for glibc", null,
                "Use a glibc distribution for the host (Debian, Ubuntu, Fedora). Plain SSH terminals still work there.");
        if (output.Contains("Exec format error", StringComparison.OrdinalIgnoreCase))
            return new HostSetupProblem(HostSetupKind.WrongArchitecture,
                "its processor cannot run the session server", null,
                "BeagleTerm's session server runs on 64-bit x86 Linux hosts.");
        if (output.Contains("error while loading shared libraries", StringComparison.Ordinal)
            || output.Contains("cannot open shared object file", StringComparison.Ordinal))
            return Library().Match(output) is { Success: true } lib ? Missing(lib.Groups[1].Value, null, os) : null;
        if (output.Contains("No usable version of libssl", StringComparison.Ordinal)) return Missing("libssl", null, os);
        if (output.Contains(HostIcu.MissingMessage, StringComparison.Ordinal)) return Missing("libicu", null, os);
        if (output.Contains("Permission denied", StringComparison.Ordinal))
            return new HostSetupProblem(HostSetupKind.NoExec,
                "programs cannot be run from its home directory (it is mounted noexec, or a policy forbids it)", null,
                "Allow programs to run from the home directory on that host.");
        return null;
    }

    private static HostSetupProblem Missing(string library, string? reason, HostOs os)
    {
        var package = PackageFor(library, os);
        var name = library.Split(".so")[0];
        return new HostSetupProblem(HostSetupKind.MissingLibrary, reason ?? $"{name} is not installed",
            package is null ? null : InstallCommand(os.Packages, package),
            $"Install {name} with the host's package manager.");
    }
}
