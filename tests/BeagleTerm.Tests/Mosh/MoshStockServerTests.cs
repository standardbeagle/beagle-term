using System.Text;
using BeagleTerm.Mosh;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Mosh;

/// <summary>Against the mosh-server a distribution ships, over a network that misbehaves.</summary>
[Trait("Category", "Integration")]
public sealed class MoshStockServerTests(MoshHostContainer host, ITestOutputHelper log) : IClassFixture<MoshHostContainer>
{
    [SkippableFact]
    public async Task The_server_is_a_stock_1_4_0_and_a_shell_works()
    {
        await using var at = Open("bash", "--norc");
        Assert.Contains("mosh 1.4.0", host.Sh("mosh-server --version 2>&1").Output);
        at.Type("echo $((40+2)) $(stty size)\r");
        await at.ShowsAsync("42 24 80");
        at.Resize(101, 31);
        at.Type("echo ü€😀 $(stty size)\r");
        await at.ShowsAsync("ü€😀 31 101");
        at.Type("exit\r");
        Assert.Equal(MoshEnd.Host, await at.EndAsync());
    }

    [SkippableFact]
    public async Task Works_with_a_third_of_all_datagrams_lost_and_others_late_or_twice()
    {
        await using var at = Open("bash", "--norc");
        (at.Network.LossPercent, at.Network.DelayMs) = (33, 80);
        for (var i = 0; i < 20; i++) { at.Type($"x{i}=$((x{i}+1))\r"); await Task.Delay(60); }
        at.Type("clear; echo sum $((x0+x5+x10+x19)); seq 1 300\r");
        await at.ShowsAsync("300");
        at.Type("clear; echo sum $((x0+x5+x10+x19))\r");
        await at.ShowsAsync("sum 4");
    }

    [SkippableFact]
    public async Task Goes_on_from_another_address()
    {
        await using var at = Open("bash", "--norc");
        at.Type("echo one$((1+1))\r");
        await at.ShowsAsync("one2");
        at.Network.MoveClient();
        at.Type("echo two$((1+1))\r");
        await at.ShowsAsync("two2");
        at.Connection.ChangeSocket();
        at.Type("echo three$((1+1))\r");
        await at.ShowsAsync("three2");
    }

    [SkippableFact]
    public async Task Output_that_only_one_way_got_through_does_not_stop_it_for_good()
    {
        await using var at = Open("bash", "--norc");
        at.Type("for i in $(seq 1 400); do echo tick$i; sleep 0.05; done; echo all$((1+1))\r");
        await at.ShowsAsync("tick5");
        at.Network.ToServerBlocked = true;  // it hears nothing of what we hold, and goes on sending
        await Task.Delay(9000);
        at.Network.ToServerBlocked = false;
        await at.ShowsAsync("all2");
        Assert.Equal(0, at.Malformed);
    }

    [SkippableFact]
    public async Task What_is_typed_while_nothing_gets_through_arrives_afterwards()
    {
        await using var at = Open("bash", "--norc");
        at.Type("echo one$((1+1))\r");
        await at.ShowsAsync("one2");
        at.Network.ToServerBlocked = at.Network.ToClientBlocked = true;
        at.Type("echo late$((1+1))\r");
        var heard = at.Connection.LastHeard;
        await Task.Delay(6000);
        Assert.Equal(heard, at.Connection.LastHeard);
        at.Network.MoveClient();
        at.Network.ToServerBlocked = at.Network.ToClientBlocked = false;
        await at.ShowsAsync("late2");
        Assert.True(at.Connection.LastHeard > heard);
    }

    [SkippableFact]
    public async Task Closing_ends_the_server_and_its_program()
    {
        await using var at = Open("sleep", "987");
        await at.Connection.Answered.WaitAsync(TestTimeouts.Hang);
        Assert.Contains("sleep 987", host.Sh("ps ax").Output);
        at.Connection.Close();
        Assert.Equal(MoshEnd.Closed, await at.EndAsync());
        await Until(() => !host.Sh("ps ax").Output.Contains("sleep 987"));
    }

    [SkippableFact]
    public async Task What_the_launch_script_starts_can_be_spoken_to()
    {
        Skip.If(host.Unavailable is not null, host.Unavailable);
        var (endpoint, problem) = host.Launch("echo by-script$((1+1)); locale charmap; sleep 30");
        Assert.Null(problem);
        using (endpoint)
        {
            Assert.Equal(host.Address, endpoint!.AddressThere);
            await using var at = new Terminal(new System.Net.IPEndPoint(host.Address, endpoint.Port), endpoint.Key);
            await at.ShowsAsync("by-script2");
            await at.ShowsAsync("UTF-8");
        }
    }

    [SkippableFact]
    public void A_host_without_mosh_server_says_so_and_how_to_get_it()
    {
        Skip.If(host.Unavailable is not null, host.Unavailable);
        Assert.Equal(0, host.Sh("mv /usr/bin/mosh-server /usr/bin/mosh-server.away").Exit);
        try
        {
            var (endpoint, problem) = host.Launch();
            Assert.Null(endpoint);
            Assert.Equal(HostSetupKind.MoshServerMissing, problem!.Kind);
            Assert.Contains("apt", problem.Command);
        }
        finally { host.Sh("mv /usr/bin/mosh-server.away /usr/bin/mosh-server"); }
    }

    [SkippableFact]
    public void A_host_without_a_UTF_8_locale_says_so()
    {
        Skip.If(host.Unavailable is not null, host.Unavailable);
        Assert.Equal(0, host.Sh("mv /usr/lib/locale /usr/lib/locale.away").Exit);
        try { Assert.Equal(HostSetupKind.MoshNoUtf8Locale, host.Launch().Problem?.Kind); }
        finally { host.Sh("mv /usr/lib/locale.away /usr/lib/locale"); }
    }

    [SkippableFact]
    public async Task Where_UDP_does_not_get_through_it_says_so()
    {
        Skip.If(host.Unavailable is not null, host.Unavailable);
        var (server, key) = host.StartServer("sleep", "5");
        using var network = new BadNetwork(server) { ToServerBlocked = true };
        using var connection = new MoshConnection(key, [network.Address], 80, 24, _ => { });
        Assert.Equal(MoshEnd.NoAnswer, await connection.RunAsync(TimeSpan.FromSeconds(1)).WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>What docs/features/mosh.md says of the scrollback, read off the real thing.</summary>
    [SkippableFact]
    public async Task Of_fast_output_only_the_last_screen_comes()
    {
        await using var at = Open("bash", "--norc");
        at.Type("seq 1 5000; echo done$((1+1))\r");
        await at.ShowsAsync("done2");
        Assert.Contains("5000", at.Text());
        var raw = at.Raw();
        log.WriteLine(Escaped(raw[..Math.Min(raw.Length, 3000)]));
        var lines = Enumerable.Range(1, 5000).Count(i => raw.Contains($"{i}\r\n") || raw.Contains($"\n{i}"));
        log.WriteLine($"{lines} of 5000 lines came");
        Assert.InRange(lines, 0, 2500);
    }

    /// <summary>For the reader of a failure or of the protocol: what the server sends for things programs do.</summary>
    [SkippableFact]
    public async Task What_the_server_sends_for_special_things()
    {
        await using var at = Open("bash", "--norc");
        async Task Show(string name, string command)
        {
            var from = at.Raw().Length;
            at.Type(command + "\r");
            await Task.Delay(700);
            log.WriteLine($"{name}: {Escaped(at.Raw()[from..])}");
        }
        log.WriteLine($"first: {Escaped(at.Raw())}");
        await Show("slow lines", "for i in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20 21 22 23 24 25 26; do echo line$i; sleep 0.02; done");
        await Show("alternate screen", @"printf '\e[?1049hALT'; sleep 0.2; printf '\e[?1049l'");
        await Show("title, bell, clipboard", @"printf '\e]0;hello\a\a\e]52;c;aGk=\a'");
        await Show("mouse, paste", @"printf '\e[?1002h\e[?1006h\e[?2004h'; sleep 0.1; printf '\e[?1002l\e[?1006l'");
        await Show("colours, link, underline", @"printf '\e[38;2;1;2;3mtrue\e[38;5;99mpal\e[0;4:3mcurly\e[0;3mital\e[0m\e]8;;http://a.b\e\\link\e]8;;\e\\'");
        await Show("cursor shape, focus", @"printf '\e[5 q\e[?1004h\e[?25l'; sleep 0.1; printf '\e[?25h'");
        await Show("question", @"printf '\e[c\e[6n\e]11;?\a'; sleep 0.1");
        var before = at.Raw().Length;
        at.Connection.Resize(80, 23);
        await Task.Delay(700);
        log.WriteLine($"resize: {Escaped(at.Raw()[before..])}");
    }

    private Terminal Open(params string[] program)
    {
        Skip.If(host.Unavailable is not null, host.Unavailable);
        var (server, key) = host.StartServer(program);
        return new Terminal(server, key);
    }

    private static string Escaped(string raw) => raw.Replace("\x1b", "\\e").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\a", "\\a").Replace("\b", "\\b");

    private static async Task Until(Func<bool> done)
    {
        using var hang = TestTimeouts.HangToken();
        while (!done()) await Task.Delay(50, hang.Token);
    }

    private sealed class Terminal : IAsyncDisposable
    {
        private readonly PtyScreen _screen = new("mosh-test", 80, 24);
        private readonly MemoryStream _raw = new();
        private readonly Task<MoshEnd> _run;

        public Terminal(System.Net.IPEndPoint server, byte[] key)
        {
            Network = new BadNetwork(server);
            Connection = new MoshConnection(key, [Network.Address], 80, 24, change =>
            {
                lock (_raw) { _raw.Write(change.Output); _screen.Feed(change.Output); }
            });
            _run = Connection.RunAsync(TimeSpan.FromSeconds(30));
        }

        public BadNetwork Network { get; }
        public MoshConnection Connection { get; }
        public int Malformed => Connection.Malformed;
        public void Resize(int cols, int rows)
        {
            lock (_raw) _screen.Resize(cols, rows);
            Connection.Resize(cols, rows);
        }
        public void Type(string text) => Connection.Type(Encoding.UTF8.GetBytes(text));
        public string Text() { lock (_raw) return string.Join('\n', _screen.TryViewportText()!.Value.Lines); }
        public string Raw() { lock (_raw) return Encoding.UTF8.GetString(_raw.ToArray()); }
        public Task<MoshEnd> EndAsync() => _run.WaitAsync(TestTimeouts.Hang);

        public async Task ShowsAsync(string text)
        {
            try { await Until(() => Text().Contains(text)); }
            catch (OperationCanceledException) { throw new Xunit.Sdk.XunitException($"never showed '{text}':\n{Text()}\nThe last bytes: {Escaped(Raw()[^Math.Min(Raw().Length, 3000)..])}"); }
        }

        public async ValueTask DisposeAsync()
        {
            Connection.Close();
            await _run.WaitAsync(TestTimeouts.Hang);
            Connection.Dispose();
            Network.Dispose();
        }
    }
}
