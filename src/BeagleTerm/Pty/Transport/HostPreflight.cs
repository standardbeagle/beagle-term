using System.Globalization;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Can this host run the session server? One script and one judge, for SSH and WSL, asked before a deploy
/// sends anything, after a start that failed, by the doctor, and by an attach-only connect that found no
/// server (<see cref="Script"/> with <c>readOnly</c>, which writes nothing).
///
/// <para>The inventory, and what becomes of each when it is missing (both payload flavors; the
/// framework-dependent one runs the same native libraries from the host's .NET):</para>
/// <list type="table">
///   <item><term>ICU</term><description>works without: <see cref="GlobalizationFallback"/>; a note in the doctor.</description></item>
///   <item><term>libssl, libcrypto</term><description>stops with the command. The daemon's first use of random bytes
///     loads OpenSSL and the runtime ends without it.</description></item>
///   <item><term>libstdc++, libgcc_s</term><description>stops with the command: the runtime links to both.</description></item>
///   <item><term>gssapi (Kerberos)</term><description>works without: loaded only when an HTTP server asks for Negotiate.</description></item>
///   <item><term>zlib, lttng, SQLite, the PTY shim</term><description>nothing needed: in the payload, or never loaded.</description></item>
///   <item><term>CA certificates, time zones</term><description>works without; a note in the doctor (HTTPS from the
///     session's PowerShell fails, local time is UTC).</description></item>
///   <item><term>glibc below <see cref="MinGlibc"/>, musl, another processor</term><description>stops, and says what to use
///     instead: no package fixes it.</description></item>
///   <item><term>tar, gzip, sed, grep, the coreutils</term><description>stops with the command: the deploy is written in them.
///     <c>setsid</c>, <c>timeout</c>, <c>awk</c>, <c>find</c>, <c>ps</c>, <c>pgrep</c>, <c>pkill</c> and
///     <c>sha256sum</c> are not asked for: every script has a path without them.</description></item>
///   <item><term>a home that is read-only or noexec, a socket directory that cannot be written</term>
///     <description>stops, and says which.</description></item>
///   <item><term>disk space</term><description>stops naming the shortfall (<see cref="StagedDeploy.SpaceCheckScript"/>).</description></item>
/// </list>
/// </summary>
internal static class HostPreflight
{
    /// <summary>The newest glibc symbol in the payload (<c>libe_sqlite3.so</c>; the runtime's own is 2.27).</summary>
    internal static readonly Version MinGlibc = new(2, 28);

    internal const string Prefix = "BEAGLE_HOST_";

    /// <summary>Printed last: a report without it was cut short and proves nothing.</summary>
    internal const string DoneLine = Prefix + "DONE=1";

    private static readonly string[] Tools =
        ["tar", "gzip", "sed", "grep", "cat", "cut", "head", "tail", "tr", "id", "mkdir", "mv", "rm", "chmod", "uname"];

    /// <summary>
    /// The questions, as POSIX shell that never exits. Facts only: what they mean is <see cref="Judge"/>'s.
    /// With <paramref name="readOnly"/> the home directory is judged by its permissions instead of by writing
    /// and running a file in it.
    /// </summary>
    internal static string Script(RemoteHostLayout layout, bool readOnly) =>
        HostIcu.DefineProbe +
        // A library by its file names: the loader's directories first, then its cache, as _icu does.
        "_lib() { for _n in \"$@\"; do " +
        "for _d in /usr/lib64 /lib64 /usr/lib/\"$(uname -m)\"-linux-gnu /lib/\"$(uname -m)\"-linux-gnu; do [ -e \"$_d/$_n\" ] && return 0; done; " +
        "if [ ! -d /usr/lib64 ] || [ -L /usr/lib64 ]; then [ -e \"/usr/lib/$_n\" ] && return 0; fi; " +
        "if [ -n \"${LD_LIBRARY_PATH:-}\" ]; then for _d in $(printf '%s' \"$LD_LIBRARY_PATH\" | tr ':' ' '); do [ -e \"$_d/$_n\" ] && return 0; done; fi; " +
        "_ldc \"$_n\" && return 0; done; return 1; }; " +
        $"echo \"{Prefix}ARCH=$(uname -m 2>/dev/null)\"; " +
        StagedDeploy.HostOsScript + "; " +
        $"_m=; for _t in {string.Join(' ', Tools)}; do command -v $_t >/dev/null 2>&1 || _m=\"$_m $_t\"; done; " +
        // busybox tar unpacks gzip by itself.
        "case \"$_m\" in *\" gzip\"*) tar --help 2>&1 | grep -qi busybox && _m=$(printf '%s' \"$_m\" | sed 's/ gzip//');; esac; " +
        $"echo \"{Prefix}NOTOOLS=$_m\"; " +
        "_c=glibc; for _l in /lib/ld-musl-*; do [ -e \"$_l\" ] && [ ! -e /lib64/ld-linux-x86-64.so.2 ] && _c=musl; done; " +
        $"echo \"{Prefix}LIBC=$_c\"; " +
        $"echo \"{Prefix}GLIBC=$({{ getconf GNU_LIBC_VERSION || ldd --version; }} 2>/dev/null | head -n 1 | sed 's/.* //')\"; " +
        "_m=; _lib libstdc++.so.6 || _m=\"$_m libstdc++\"; _lib libgcc_s.so.1 || _m=\"$_m libgcc_s\"; " +
        "_lib libssl.so.3 libssl.so.1.1 libssl.so.10 libssl.so.1.0.2 libssl.so.1.0.0 || _m=\"$_m libssl\"; " +
        $"echo \"{Prefix}NOLIBS=$_m\"; " +
        "_m=; _icu || _m=\"$_m icu\"; " +
        "[ -s /etc/ssl/certs/ca-certificates.crt ] || [ -s /etc/pki/tls/certs/ca-bundle.crt ] || [ -s /etc/ssl/ca-bundle.pem ] || " +
        "[ -s /etc/ssl/cert.pem ] || [ -n \"${SSL_CERT_FILE:-}${SSL_CERT_DIR:-}\" ] || _m=\"$_m ca\"; " +
        "[ -d /usr/share/zoneinfo ] || _m=\"$_m tz\"; " +
        $"echo \"{Prefix}BASIC=$_m\"; " +
        (readOnly
            ? "if [ -d \"$HOME\" ] && [ -w \"$HOME\" ]; then _h=ok; else _h=readonly; fi; "
            : $"_t=\"$HOME/{layout.ServerDirName}.probe-$$\"; _h=readonly; " +
              "if { printf '#!/bin/sh\\nexit 0\\n' > \"$_t\"; } 2>/dev/null; then " +
              "chmod +x \"$_t\" 2>/dev/null; if \"$_t\" 2>/dev/null; then _h=ok; else _h=noexec; fi; rm -f \"$_t\"; fi; ") +
        $"echo \"{Prefix}HOME=$_h\"; " +
        layout.SocketPathPrologue + "; " +
        // The running server's own start environment: was it started in the fallback?
        "_PID=" + RemoteConnectionBase.ReadPidFile + "; [ -n \"$_PID\" ] && " +
        $"tr '\\000' '\\n' < \"/proc/$_PID/environ\" 2>/dev/null | grep -q '^{GlobalizationFallback.MarkerVariable}=' && echo '{Prefix}SERVER=basic'; " +
        "_d=\"$_BD\"; while [ -n \"$_d\" ] && [ ! -e \"$_d\" ]; do _d=\"${_d%/*}\"; done; " +
        $"if [ -d \"${{_d:-/}}\" ] && [ -w \"${{_d:-/}}\" ]; then echo '{Prefix}SOCKDIR=ok'; else echo '{Prefix}SOCKDIR=readonly'; fi; " +
        $"echo '{DoneLine}'";

    /// <summary>
    /// Asked first on a connection, before any script: one line that cmd, PowerShell and <c>sh</c> all accept, where
    /// only Windows has a value to print. It must reach the login shell as it is (no <c>sh -c</c> around it). An
    /// <c>sh</c> that Git put on a Windows PATH answers too, through <c>$OS</c>.
    /// </summary>
    internal const string WindowsQuestion = "echo " + Prefix + "OS=%OS% $env:OS $OS";

    internal static bool AnswersWindows(string? output) => output?.Contains("Windows_NT", StringComparison.Ordinal) == true;

    /// <summary>What a report means: why the host cannot run the server, if it cannot, and what will be missing if it can.</summary>
    internal sealed record Verdict(HostSetupProblem? Problem, IReadOnlyList<HostLimit> Limits, HostOs Os, bool ServerStartedWithoutIcu = false)
    {
        /// <summary>Nothing learned: never a reason to stop.</summary>
        internal static readonly Verdict Unknown = new(null, [], HostOs.Unknown);
    }

    /// <param name="arm64">This build carries a server for 64-bit ARM (none is shipped today).</param>
    internal static Verdict Judge(string? output, bool arm64 = false)
    {
        var lines = (output ?? "").Split('\n').Select(l => l.Trim()).ToList();
        if (!lines.Contains(DoneLine)) return Verdict.Unknown;

        string Fact(string name) =>
            lines.LastOrDefault(l => l.StartsWith($"{Prefix}{name}=", StringComparison.Ordinal))?[(Prefix.Length + name.Length + 1)..] ?? "";
        string[] Words(string name) => Fact(name).Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var os = HostOs.Parse(lines.Where(l => l.StartsWith(StagedDeploy.OsMarker, StringComparison.Ordinal))
            .Select(l => l[StagedDeploy.OsMarker.Length..]));
        var basic = Words("BASIC");
        var limits = HostLimit.All.Where(l => basic.Contains(l.Token)).ToList();
        return new Verdict(Problem(), limits, os, Fact("SERVER") == "basic");

        // What no package fixes first: installing a library on such a host would lead nowhere.
        HostSetupProblem? Problem()
        {
            if (Fact("ARCH") is { Length: > 0 } arch && arch != "x86_64" && !(arm64 && arch == "aarch64")) return HostSetup.Architecture(arch);
            if (Fact("LIBC") == "musl") return HostSetup.Musl;
            if (Version.TryParse(Fact("GLIBC"), out var glibc) && glibc < MinGlibc)
                return HostSetup.GlibcTooOld(MinGlibc.ToString(2), glibc.ToString(2));
            if (Fact("HOME") == "noexec") return HostSetup.NoExec;
            if (Fact("HOME") == "readonly") return HostSetup.HomeNotWritable;
            if (Fact("SOCKDIR") == "readonly") return HostSetup.NoSocketDirectory;
            return HostSetup.Missing(
                Words("NOTOOLS").Where(Tools.Contains).ToList(),
                Words("NOLIBS").Where(l => l is "libstdc++" or "libgcc_s" or "libssl").ToList(), os);
        }
    }
}

/// <summary>Something the server works without, what the user loses, and the library or package that brings it back.</summary>
internal sealed record HostLimit(string Token, string Needs, string Name, string Effect)
{
    internal static readonly IReadOnlyList<HostLimit> All =
    [
        new("icu", "libicu", "ICU", "PowerShell sorts and formats text the same for every language"),
        new("ca", "ca-certificates", "The CA certificates", "HTTPS requests from the session's PowerShell are refused"),
        new("tz", "tzdata", "The time zone data", "the session shows times in UTC"),
    ];
}
