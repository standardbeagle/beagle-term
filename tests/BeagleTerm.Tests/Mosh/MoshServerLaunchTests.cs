using System.Diagnostics;
using System.Text;
using BeagleTerm.Mosh;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Pty.Transport.Mosh;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Mosh;

/// <summary>What is run on the host to start its mosh-server, and what is made of the answer.</summary>
public sealed class MoshServerLaunchTests
{
    private const string Key = "4NeCCgvZFe2RnPgrcU1PQw"; // made up
    private const string Ssh = "workspace://dev@devbox";

    private static (MoshServerEndpoint? Endpoint, HostSetupProblem? Problem) Read(string answer) => MoshServerLaunch.Read(Encoding.UTF8.GetBytes(answer), Ssh);

    [Fact]
    public void The_endpoint_is_found_behind_whatever_the_login_prints_and_the_answer_is_wiped()
    {
        var answer = Encoding.UTF8.GetBytes($"Welcome!\r\nMOSH CONNECT soon\r\nBEAGLE-MOSH at 10.0.0.7 51234 192.168.4.2 22\r\n\r\nMOSH CONNECT 60001 {Key}\r\n\r\nmosh-server (mosh 1.4.0)\r\n");
        var (endpoint, problem) = MoshServerLaunch.Read(answer, Ssh);
        Assert.Null(problem);
        Assert.Equal(60001, endpoint!.Port);
        Assert.Equal("192.168.4.2", endpoint.AddressThere!.ToString());
        Assert.Equal(Convert.FromBase64String(Key + "=="), endpoint.Key);
        Assert.All(answer, b => Assert.Equal(0, b));

        Assert.DoesNotContain(Key, endpoint.ToString());
        endpoint.Dispose();
        Assert.All(endpoint.Key, b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Connection to devbox closed.\n")]
    [InlineData("MOSH CONNECT 60001\n")]
    [InlineData("MOSH CONNECT 0 4NeCCgvZFe2RnPgrcU1PQw\n")]
    [InlineData("MOSH CONNECT 70000 4NeCCgvZFe2RnPgrcU1PQw\n")]
    [InlineData("MOSH CONNECT -1 4NeCCgvZFe2RnPgrcU1PQw\n")]
    [InlineData("MOSH CONNECT 60001 4NeCCgvZFe2RnPgrcU1PQ\n")]
    [InlineData("MOSH CONNECT 60001 4NeCCgvZFe2RnPgrcU1PQwAA\n")]
    [InlineData("MOSH CONNECT 60001 4NeCCgvZFe2RnPg cU1PQw\n")]
    public void Anything_else_is_no_endpoint(string answer) => Assert.Equal((null, null), Read(answer));

    [Theory]
    [InlineData("ubuntu debian", "apt-get install -y mosh")]
    [InlineData("fedora ", "dnf install -y mosh")]
    [InlineData("Darwin ", "brew install mosh")]
    [InlineData("plan9 ", null)]
    public void Without_a_mosh_server_it_says_how_to_get_one_and_offers_ssh(string system, string? command)
    {
        var (endpoint, problem) = Read($"BEAGLE-MOSH missing {system}\n");
        Assert.Null(endpoint);
        Assert.Equal((HostSetupKind.MoshServerMissing, Ssh), (problem!.Kind, problem.SshUri));
        if (command is null) Assert.Null(problem.Command);
        else Assert.Contains(command, problem.Command);
    }

    [Theory]
    [InlineData("BEAGLE-MOSH locale\n")]
    [InlineData("BEAGLE-MOSH at 1 2 3 4\nmosh-server needs a UTF-8 native locale to run.\n")]
    public void Without_a_UTF8_locale_it_says_so(string answer) => Assert.Equal(HostSetupKind.MoshNoUtf8Locale, Read(answer).Problem!.Kind);

    [Theory]
    [InlineData("BEAGLE-MOSH at 1 2 3 4\n", false)]
    [InlineData("MOSH CONNECT 60001 4NeCCg", false)]
    [InlineData("MOSH CONNECT 60001 4NeCCgvZFe2RnPgrcU1PQw\r\n", true)]
    [InlineData("motd\nBEAGLE-MOSH missing debian\n", true)]
    [InlineData("BEAGLE-MOSH locale\n", true)]
    public void The_reader_waits_until_the_line_that_settles_it_is_whole(string sofar, bool complete) =>
        Assert.Equal(complete, MoshServerLaunch.IsComplete(Encoding.UTF8.GetBytes(sofar)));

    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData("htop", null, null, "'htop'")]
    [InlineData("sh", "-c|echo $HOME && ls", null, "echo $HOME && ls")]
    [InlineData("vim", "my file|it's", null, "'vim' 'my file' 'it'\\''s'")]
    public void A_program_becomes_one_line_for_the_shell_there(string? command, string? args, string? folder, string? line) =>
        Assert.Equal(line, MoshStarter.LineOf(command, args?.Split('|'), folder));

    [Theory]
    [InlineData("192.0.2.1", "10.0.0.7", "192.0.2.1 10.0.0.7")]
    [InlineData("192.0.2.1", "127.0.0.1", "192.0.2.1")] // the host's own loopback is another computer's here
    [InlineData("127.0.0.2", "127.0.0.1", "127.0.0.2 127.0.0.1")]
    [InlineData("192.0.2.1", "255.255.255.255", "192.0.2.1")]
    [InlineData("192.0.2.1", "239.1.2.3", "192.0.2.1")]
    public async Task What_the_host_says_of_its_address_is_taken_only_when_it_can_be_its_own(string name, string there, string tried)
    {
        var config = Assert.IsType<MoshTransportConfig>(TransportConfig.Parse($"mosh://dev@{name}"));
        using var endpoint = new MoshServerEndpoint(60001, System.Net.IPAddress.Parse(there), new byte[16]);
        var hosts = await MoshStarter.AddressesAsync(config, endpoint, CancellationToken.None);
        Assert.Equal(tried, string.Join(' ', hosts.Select(h => h.Address)));
    }

    /// <summary>The script itself, under this computer's sh with a stand-in for mosh-server.</summary>
    [SkippableTheory]
    [InlineData("C.UTF-8", null, "C.UTF-8")]
    [InlineData("POSIX", null, "other")]
    [InlineData("POSIX", "echo 'a b' | tr a c", "other")]
    public void The_script_starts_the_server_with_a_UTF8_locale(string locale, string? line, string expected)
    {
        Skip.If(OperatingSystem.IsWindows(), "needs a POSIX shell");
        using var dir = TestTempDir.Create("mosh-launch");
        Program(dir.Path, "mosh-server", "printf 'args'; printf ' [%s]' \"$@\"; echo; echo \"locale $LC_ALL\"; echo \"tmout $MOSH_SERVER_NETWORK_TMOUT\"");
        // A host whose locales are these three, and C.UTF-8 is not one of them unless it is asked for by name in LC_ALL.
        Program(dir.Path, "locale", """
            case "$1" in
              charmap) case "$LC_ALL" in C.UTF-8) [ "$HOST" = yes ] && echo UTF-8 || echo ANSI_X3.4-1968;; other.utf8) echo UTF-8;; *) echo ANSI_X3.4-1968;; esac;;
              -a) printf 'C\nother.utf8\nPOSIX\n';;
            esac
            """);
        var answer = Run(MoshServerLaunch.Script(line), $"{dir.Path}:/usr/bin:/bin", dir.Path, ("LC_ALL", locale), ("HOST", locale == "C.UTF-8" ? "yes" : "no"));
        Assert.Contains("BEAGLE-MOSH at 1.1.1.1 5 2.2.2.2 22", answer);
        Assert.Contains($"locale {expected}", answer);
        Assert.Contains("tmout 2592000", answer);
        Assert.Contains("args [new] [-s] [-c] [256]", answer);
        if (line is null) Assert.DoesNotContain("[--]", answer);
        else Assert.Contains($"[--] [/bin/sh] [-lc] [{line}]", answer);
    }

    [SkippableFact]
    public void The_script_says_what_is_missing()
    {
        Skip.If(OperatingSystem.IsWindows(), "needs a POSIX shell");
        Skip.If(File.Exists("/usr/local/bin/mosh-server") || File.Exists("/opt/homebrew/bin/mosh-server"), "this computer has a mosh-server where the script looks");
        using var dir = TestTempDir.Create("mosh-launch");
        Assert.Equal(HostSetupKind.MoshServerMissing, Read(Run(MoshServerLaunch.Script(null), dir.Path, dir.Path)).Problem?.Kind);

        Program(dir.Path, "mosh-server", "echo started");
        Program(dir.Path, "locale", "[ \"$1\" = -a ] || echo ANSI_X3.4-1968");
        var none = Run(MoshServerLaunch.Script(null), $"{dir.Path}:/usr/bin:/bin", dir.Path);
        Assert.Equal(HostSetupKind.MoshNoUtf8Locale, Read(none).Problem?.Kind);
        Assert.DoesNotContain("started", none);
    }

    private static void Program(string folder, string name, string body)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, $"#!/bin/sh\n{body.ReplaceLineEndings("\n")}\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string Run(string script, string path, string home, params (string Name, string Value)[] more)
    {
        var psi = new ProcessStartInfo("/bin/sh") { WorkingDirectory = home, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.Environment.Clear();
        foreach (var (name, value) in more.Concat([("PATH", path), ("HOME", home), ("SHELL", "/bin/sh"), ("SSH_CONNECTION", "1.1.1.1 5 2.2.2.2 22")])) psi.Environment[name] = value;
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        using var process = Process.Start(psi)!;
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync().WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult();
        Assert.True(process.WaitForExit(TestTimeouts.Hang));
        Assert.Equal("", error.WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult());
        return output;
    }
}
