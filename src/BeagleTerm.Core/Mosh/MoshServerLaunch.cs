using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.Mosh;

/// <summary>Where a started <c>mosh-server</c> listens, and the key of its one session. Dispose it: that wipes the key.</summary>
internal sealed class MoshServerEndpoint(int port, IPAddress? addressThere, byte[] key) : IDisposable
{
    public int Port { get; } = port;

    /// <summary>The address SSH reached it at, as the host itself sees it. Behind a translating router that is not the one to dial.</summary>
    public IPAddress? AddressThere { get; } = addressThere;
    public byte[] Key { get; } = key;

    /// <summary>Never the key: this is what a log or an exception would print.</summary>
    public override string ToString() => $"mosh-server on UDP port {Port}";
    public void Dispose() => CryptographicOperations.ZeroMemory(Key);
}

/// <summary>Starting <c>mosh-server</c> over an SSH sign-in: the one script that is run there, and the reading of its answer.</summary>
internal static class MoshServerLaunch
{
    /// <summary>More than this before the answer is not a login message any more.</summary>
    public const int MaxAnswer = 64 * 1024;

    private const string Mark = "BEAGLE-MOSH";

    /// <summary>
    /// A POSIX script. It looks for <c>mosh-server</c> also where a login without a terminal often doesn't, keeps the account's own
    /// locale when that is UTF-8 and else takes one the host has, and starts the server on the address SSH came in at (<c>-s</c>).
    /// A server that has heard nothing for 30 days ends, unless the account says otherwise: a computer that never comes back
    /// would leave it there for ever.
    /// </summary>
    /// <param name="line">A command line for the user's shell there; null for the shell itself.</param>
    public static string Script(string? line)
    {
        const string find = """
            command -v mosh-server >/dev/null 2>&1 || PATH="$PATH:/usr/local/bin:/opt/homebrew/bin:/opt/local/bin:/home/linuxbrew/.linuxbrew/bin:$HOME/.local/bin"
            command -v mosh-server >/dev/null 2>&1 || { echo "BEAGLE-MOSH missing $(. /etc/os-release 2>/dev/null; echo "${ID:-$(uname -s)} $ID_LIKE")"; exit 0; }
            utf8() { case "$(LC_ALL="$1" locale charmap 2>/dev/null)" in UTF-8|utf-8|UTF8|utf8) return 0;; esac; return 1; }
            if command -v locale >/dev/null 2>&1; then
              case "$(locale charmap 2>/dev/null)" in UTF-8|utf-8|UTF8|utf8) ;; *)
                found=
                for l in C.UTF-8 en_US.UTF-8 $(locale -a 2>/dev/null | grep -i 'utf-*8' | head -n 5); do
                  if utf8 "$l"; then found=$l; break; fi
                done
                if [ -z "$found" ]; then echo "BEAGLE-MOSH locale"; exit 0; fi
                LC_ALL=$found; export LC_ALL;;
              esac
            else
              LC_ALL=C.UTF-8; export LC_ALL
            fi
            : "${MOSH_SERVER_NETWORK_TMOUT:=2592000}"; export MOSH_SERVER_NETWORK_TMOUT
            echo "BEAGLE-MOSH at $SSH_CONNECTION"

            """;
        var program = line is null ? "" : $" -- \"${{SHELL:-/bin/sh}}\" -lc {PosixShell.Quote(line)}";
        return find.ReplaceLineEndings("\n") + $"exec mosh-server new -s -c 256{program} 2>&1\n";
    }

    /// <summary>
    /// The endpoint in <paramref name="answer"/>, or why there is none. The answer holds the key, so it is not to be logged, and is
    /// wiped here.
    /// </summary>
    public static (MoshServerEndpoint? Endpoint, HostSetupProblem? Problem) Read(Span<byte> answer, string sshUri)
    {
        try
        {
            IPAddress? at = null;
            for (var rest = (ReadOnlySpan<byte>)answer; !rest.IsEmpty;)
            {
                var end = rest.IndexOf((byte)'\n');
                var line = (end < 0 ? rest : rest[..end]).Trim(" \r"u8);
                rest = end < 0 ? default : rest[(end + 1)..];
                if (line.StartsWith("BEAGLE-MOSH missing"u8))
                    return (null, Missing(Encoding.UTF8.GetString(line["BEAGLE-MOSH missing"u8.Length..]), sshUri));
                if (line.StartsWith("BEAGLE-MOSH locale"u8)) return (null, NoLocale(sshUri));
                if (line.StartsWith("BEAGLE-MOSH at "u8))
                {
                    var words = Encoding.ASCII.GetString(line).Split(' ');
                    if (words.Length >= 5) IPAddress.TryParse(words[4], out at);
                }
                if (line.StartsWith("MOSH CONNECT "u8) && Connect(line["MOSH CONNECT "u8.Length..]) is { } found)
                    return (new MoshServerEndpoint(found.Port, at, found.Key), null);
            }
            // mosh-server's own words when it does not like the locale after all.
            return (null, answer.IndexOf("UTF-8"u8) >= 0 ? NoLocale(sshUri) : null);
        }
        finally { CryptographicOperations.ZeroMemory(answer); }
    }

    /// <summary>Whether what has come so far settles it, so that the reader need not wait for the channel to close.</summary>
    public static bool IsComplete(ReadOnlySpan<byte> answer)
    {
        foreach (var start in (ReadOnlySpan<string>)["MOSH CONNECT ", Mark + " missing", Mark + " locale"])
        {
            var at = answer.IndexOf(Encoding.ASCII.GetBytes(start));
            if (at >= 0 && answer[at..].Contains((byte)'\n')) return true;
        }
        return false;
    }

    private static (int Port, byte[] Key)? Connect(ReadOnlySpan<byte> rest)
    {
        var space = rest.IndexOf((byte)' ');
        if (space < 1 || !int.TryParse(rest[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535) return null;
        Span<char> text = stackalloc char[22];
        if (rest.Length - space - 1 != text.Length) return null;
        for (var i = 0; i < text.Length; i++) text[i] = (char)rest[space + 1 + i];
        var key = GC.AllocateArray<byte>(Ocb3.KeyBytes, pinned: true);
        var ok = MoshSealer.TryReadKey(text, key);
        text.Clear();
        return ok ? (port, key) : null;
    }

    private static HostSetupProblem Missing(string system, string sshUri)
    {
        var words = system.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var os = HostOs.Parse([$"ID={words.FirstOrDefault()}", $"ID_LIKE={string.Join(' ', words.Skip(1))}"]);
        var command = os.Id == "darwin" ? "brew install mosh" : HostSetup.InstallCommand(os.Packages, "mosh");
        return new HostSetupProblem(HostSetupKind.MoshServerMissing, "mosh-server is not installed there", command,
            command is null ? "Install the package 'mosh' there, or connect over SSH, which needs nothing more." : null) { SshUri = sshUri };
    }

    private static HostSetupProblem NoLocale(string sshUri) =>
        new(HostSetupKind.MoshNoUtf8Locale, "it has no UTF-8 locale, and mosh-server does not start without one", null,
            "Install or generate one there, such as en_US.UTF-8, or connect over SSH, which needs none.") { SshUri = sshUri };

    /// <summary>The sign-in worked, the server runs, and nothing it sends arrives.</summary>
    public static HostSetupProblem UdpBlocked(int port, string sshUri) =>
        new(HostSetupKind.MoshUdpBlocked, $"mosh-server started there, but nothing came back from UDP port {port}", null,
            "Mosh needs UDP ports 60000 to 61000 open to that computer, through every firewall in between. SSH works without them.") { SshUri = sshUri };
}
