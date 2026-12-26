using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using BeagleTerm.PtyHost;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>
/// A terminal in the PTY host that is held up by a session server which acknowledges output and does not have it stored yet: how
/// far the host reads, and that typing, a new size and an end still work. On Windows a program is only given a key while its
/// output is read, so the host keeps a part of its ring for that.
/// Models: host-output-ack.kdl and host-held-input.kdl in tests/Statewalk/models/checked.
/// </summary>
[Trait("Category", "Integration")]
[Collection("PtyHost")]
public sealed class HostHeldInputTests : IAsyncLifetime
{
    private const int Ring = 1024 * 1024;
    private const int OutputOnly = Ring - RingRoom.InputReserve;
    private const int Endless = 100_000_000;
    private static readonly string NoLimit = $"{4 * TestTimeouts.Hang.TotalMilliseconds:0}";
    private readonly ShortSocketDir _temp = ShortSocketDir.Create("hostheld");
    private PtyHostRouting.Options? _options;

    private string In(string file) => Path.Combine(_temp.Path, file);
    private bool Said(string word) => File.Exists(In(word));

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_options is not null && await PtyHostClient.ConnectAsync(_options.PipeName, TimeSpan.FromMilliseconds(500), CancellationToken.None) is { } c)
            await using (c)
            {
                foreach (var s in await c.ListAsync(CancellationToken.None)) Close(c, s.Session);
                await Task.Delay(200);
            }
        _temp.Dispose();
    }

    private static void Close(PtyHostClient client, uint session) => client.SendControl(new JsonObject { ["op"] = "close", ["session"] = session });

    // ── the program and its session server ──

    /// <summary>
    /// Writes numbered lines and says "done" after the last. Beside that it reads one line of keys and puts it into "typed", and
    /// says "resized" once it is 100 columns wide.
    /// </summary>
    private PtyOptions Program(int lines = Endless) => PtyHostTests.Shell(OperatingSystem.IsWindows()
        ? $$"""
            $keys = [powershell]::Create();
            [void]$keys.AddScript({ param($to) $s = ''; while (($k = [Console]::ReadKey($true).KeyChar) -ne [char]13) { $s += $k }; [IO.File]::WriteAllText($to + '.new', $s); [IO.File]::Move($to + '.new', $to) }).AddArgument('{{In("typed")}}');
            [void]$keys.BeginInvoke();
            $size = [powershell]::Create();
            [void]$size.AddScript({ param($to) while ([Console]::WindowWidth -ne 100) { Start-Sleep -Milliseconds 50 }; [IO.File]::WriteAllText($to, '') }).AddArgument('{{In("resized")}}');
            [void]$size.BeginInvoke();
            $rest = 'x' * 60;
            for ($i = 1; $i -le {{lines}}; $i++) { [Console]::Out.WriteLine('line-' + $i.ToString('D9') + ' ' + $rest) };
            [IO.File]::WriteAllText('{{In("done")}}', '');
            """.ReplaceLineEndings(" ")
        : $"stty -opost -echo; rest=$(head -c 60 /dev/zero | tr '\\0' x); trap \": > '{In("resized")}'\" WINCH; " +
          $"(awk -v rest=$rest 'BEGIN {{ for (i = 1; i <= {lines}; i++) printf \"line-%09d %s\\n\", i, rest }}'; : > '{In("done")}') & " +
          $"IFS= read -r typed; printf %s \"$typed\" > '{In("typed.new")}'; mv '{In("typed.new")}' '{In("typed")}'; while :; do sleep 0.05; done");

    /// <summary>
    /// Writes for ever, and beside that puts each key into "keys" as soon as it has it: on Unix the bytes, on Windows the character,
    /// or the key's name if it has none, with "Alt+" before it.
    /// </summary>
    private PtyOptions KeyReader() => PtyHostTests.Shell(OperatingSystem.IsWindows()
        ? $$"""
            $keys = [powershell]::Create();
            [void]$keys.AddScript({ param($to) [void][Console]::KeyAvailable; [IO.File]::WriteAllText($to, ''); while ($true) { $k = [Console]::ReadKey($true); $s = [string]$k.KeyChar; if ([int]$k.KeyChar -eq 0) { $s = [string]$k.Key }; if ($k.Modifiers -band [ConsoleModifiers]::Alt) { $s = 'Alt+' + $s }; [IO.File]::AppendAllText($to, $s) } }).AddArgument('{{In("keys")}}');
            [void]$keys.BeginInvoke();
            while (-not [IO.File]::Exists('{{In("keys")}}')) { Start-Sleep -Milliseconds 20 };
            $rest = 'x' * 60;
            for ($i = 1; $i -le {{Endless}}; $i++) { [Console]::Out.WriteLine('line-' + $i.ToString('D9') + ' ' + $rest) };
            """.ReplaceLineEndings(" ")
        : $"stty raw -echo; yes line-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx & exec dd bs=1 of='{In("keys")}' 2>/dev/null");

    /// <summary>
    /// Writes for ever, and once "read" is there puts into "k" how many keys came before the first k, which is to come after
    /// <paramref name="paste"/> of them. It reads them in blocks: one by one, PowerShell takes minutes for a long paste.
    /// </summary>
    private PtyOptions PasteReader(int paste) => PtyHostTests.Shell(OperatingSystem.IsWindows()
        ? $$"""
            $keys = [powershell]::Create();
            [void]$keys.AddScript({ param($go, $to) while (-not [IO.File]::Exists($go)) { [Threading.Thread]::Sleep(50) };
                $c = Add-Type -Name Raw -Namespace Held -PassThru -MemberDefinition '[DllImport("kernel32")] public static extern IntPtr GetStdHandle(int n); [DllImport("kernel32")] public static extern bool SetConsoleMode(IntPtr h, int m);';
                [void]$c::SetConsoleMode($c::GetStdHandle(-10), 0);
                $in = [IO.StreamReader]::new([Console]::OpenStandardInput(), [Text.Encoding]::ASCII, $false, 65536); $n = 0;
                $part = [char[]]::new(65536);
                while (($got = $in.Read($part, 0, $part.Length)) -gt 0) { $at = [Array]::IndexOf($part, [char]'k', 0, $got); if ($at -ge 0) { $n += $at; break }; $n += $got };
                [IO.File]::WriteAllText($to + '.new', [string]$n); [IO.File]::Move($to + '.new', $to) }).AddArgument('{{In("read")}}').AddArgument('{{In("k")}}');
            [void]$keys.BeginInvoke();
            $rest = 'x' * 60;
            for ($i = 1; $i -le {{Endless}}; $i++) { [Console]::Out.WriteLine('line-' + $i.ToString('D9') + ' ' + $rest) };
            """.ReplaceLineEndings(" ")
        : $"stty raw -echo; yes line-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx & while [ ! -e '{In("read")}' ]; do sleep 0.05; done; " +
          $"n=$(head -c {paste + 1} | tr k '\\n' | head -n 1 | tr -d '\\n' | wc -c | tr -d ' '); printf %s $n > '{In("k.new")}'; mv '{In("k.new")}' '{In("k")}'; wait");

    private string Keys()
    {
        if (!Said("keys")) return "";
        // Shared, so that the program can write its next key meanwhile.
        using var file = new StreamReader(new FileStream(In("keys"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return file.ReadToEnd();
    }

    private static string AsRead(string sent, string key) => OperatingSystem.IsWindows() ? key : sent;

    /// <summary>What a session server does with a terminal: it reads, and once <see cref="Stores"/> is set it says so.</summary>
    private sealed class Taker
    {
        private readonly HostPtyConnection _connection;
        private readonly MemoryStream _text = new();
        private readonly CancellationTokenSource _stop = new();
        private bool _stores;
        private long _storedTo;

        public Taker(HostPtyConnection connection, bool stores = false)
        {
            (_connection, _stores) = (connection, stores);
            Ended = ReadAsync();
        }

        public Task Ended { get; }
        public long Read => _connection.Consumed;
        public uint Session => _connection.Session;
        public int Pid => _connection.Pid;
        public string Text { get { lock (_text) return Encoding.UTF8.GetString(_text.GetBuffer(), 0, (int)_text.Length); } }

        public void Store()
        {
            lock (_text)
            {
                _stores = true;
                SayStored();
            }
        }

        /// <summary>Says so, and notes how far: a read that returned meanwhile may or may not be in what was said, so then it says it again.</summary>
        private void SayStored()
        {
            do
            {
                _storedTo = _connection.Consumed;
                _connection.Stored();
            }
            while (_connection.Consumed != _storedTo);
        }

        /// <summary>From here on nothing more is stored. The offset up to which it was.</summary>
        public long StoreNoMore()
        {
            lock (_text)
            {
                _stores = false;
                return _storedTo;
            }
        }

        /// <summary>Reads no more, as a server that hands its terminals over: a read that goes on would take the terminal back.</summary>
        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            await Ended.WaitAsync(TestTimeouts.Hang);
        }

        public void Type(string keys) => _connection.WriterStream.Write(Encoding.UTF8.GetBytes(keys));
        public void Resize() => _connection.Resize(100, 40);

        private async Task ReadAsync()
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (await _connection.ReaderStream.ReadAsync(buffer, _stop.Token) is > 0 and var n)
                {
                    lock (_text)
                    {
                        _text.Write(buffer, 0, n);
                        if (_stores) SayStored();
                    }
                }
            }
            catch (OperationCanceledException) { }
        }
    }

    private async Task<PtyHostClient> StartHostAsync(params string[] extra)
    {
        PtyHostRouting.Start(_options = PtyHostTests.NewOptions(_temp.Path, extra));
        return await ConnectAsync();
    }

    private async Task<PtyHostClient> ConnectAsync()
    {
        PtyHostClient? client = null;
        await UntilAsync(async () => (client = await PtyHostClient.ConnectAsync(_options!.PipeName, TimeSpan.FromMilliseconds(500), CancellationToken.None)) is not null,
            () => "the host to answer");
        return client!;
    }

    /// <summary>A program whose output is read and not said to be stored, until the host reads no further.</summary>
    private static async Task<Taker> HeldUpAsync(PtyHostClient client, PtyOptions program, bool reserveUsed = false)
    {
        var taker = new Taker(await client.SpawnAsync(program, CancellationToken.None));
        await ReadsToAsync(taker, OutputOnly);
        for (var read = OutputOnly + RingRoom.InputAllowance; reserveUsed && read <= Ring; read += RingRoom.InputAllowance)
        {
            taker.Type("k");
            await ReadsToAsync(taker, read);
        }
        return taker;
    }

    /// <summary>The program writes on for ever, so the host stops exactly at its bound, and stays there.</summary>
    private static async Task ReadsToAsync(Taker taker, long bound) =>
        await UntilAsync(() => Task.FromResult(taker.Read >= bound), () => $"the host to read to {bound}; it is at {taker.Read}");

    private static async Task StaysAtAsync(Taker taker, long bound)
    {
        await ReadsToAsync(taker, bound);
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.Equal(bound, taker.Read);
    }

    /// <summary>The host answers in order, so it has what was typed before this.</summary>
    private static Task HostHasInputAsync(PtyHostClient client) => client.ListAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    /// <summary>On Windows a file just renamed is there before the rename has let go of it: read it with <see cref="SharedFile"/>.</summary>
    private Task SaidAsync(string word) => UntilAsync(() => Task.FromResult(Said(word)), () => $"the program to say '{word}'");

    private static async Task UntilAsync(Func<Task<bool>> condition, Func<string> what)
    {
        var sw = Stopwatch.StartNew();
        while (!await condition())
        {
            if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException($"timed out waiting for {what()}");
            await Task.Delay(20);
        }
    }

    private string HostLog()
    {
        using var log = new StreamReader(new FileStream(_options!.LogPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return log.ReadToEnd();
    }

    private static int[] Lines(string text) =>
        System.Text.RegularExpressions.Regex.Matches(text, @"line-(\d{9})").Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();

    // ── keys ──

    /// <summary>
    /// The number the reserve is built on: the program has a key after no more than one allowance. On Windows it is what this
    /// Windows needs, so one that needs more fails here. A key can be several bytes, and is one key all the same.
    /// </summary>
    [Theory]
    [InlineData("k", "k")]
    [InlineData("\u001b[A", "UpArrow")]
    [InlineData("\u001b[15~", "F5")]
    [InlineData("\u001bx", "Alt+x")]
    [InlineData("\u00e9", "\u00e9")]
    public async Task AKey_ReachesAProgramThatIsHeldUp_WithinItsAllowance(string sent, string key)
    {
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        var taker = await HeldUpAsync(client, KeyReader());
        await StaysAtAsync(taker, OutputOnly);

        taker.Type(sent);

        // The whole of it: on Linux the bytes are written one at a time.
        await UntilAsync(() => Task.FromResult(Keys() == AsRead(sent, key)), () => $"the program to have {key}; it has '{Keys()}'");
        await StaysAtAsync(taker, OutputOnly + RingRoom.InputAllowance);
        Assert.Equal(AsRead(sent, key), Keys());
    }

    /// <summary>
    /// Several keys sent as one input have one allowance together. On Windows a program that reads key by key can then have only
    /// the first ones until its output goes on: how many is up to the console, but they come in order and all of them come.
    /// </summary>
    [Fact]
    public async Task KeysSentTogether_ComeInOrder_AndTheRestWithTheNextOutput()
    {
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        var taker = await HeldUpAsync(client, KeyReader());
        await StaysAtAsync(taker, OutputOnly);

        taker.Type("k\r");

        await StaysAtAsync(taker, OutputOnly + RingRoom.InputAllowance);
        Assert.StartsWith(Keys(), "k\r", StringComparison.Ordinal);
        taker.Store();
        await UntilAsync(() => Task.FromResult(Keys().Length >= 2), () => $"both keys; the program has {Keys().Length}");
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.Equal("k\r", Keys());
    }

    /// <summary>
    /// The host reads one allowance further for a whole paste. The key after it is an input of its own, and gets its allowance once
    /// the terminal has accepted the paste: before that it could not be given to the program anyway.
    /// </summary>
    [Fact]
    public async Task APaste_IsOneInput_HoweverLongItIs()
    {
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        File.WriteAllText(In("read"), "");
        var taker = await HeldUpAsync(client, PasteReader(2 * PtyHostProtocol.MaxOutputChunk - 1));

        // Its frames one by one: the second would show an allowance of its own, now that the first one's is used up. (Not on a
        // Windows console that is still taking the first; a Unix terminal whose program reads takes it at once.) The second is a full one too, so that
        // the client has to say that the paste ends there, or the key would count as more of it.
        client.Enqueue(PtyHostFrames.Input(taker.Session, Encoding.UTF8.GetBytes(new string('p', PtyHostProtocol.MaxOutputChunk))));
        await StaysAtAsync(taker, OutputOnly + RingRoom.InputAllowance);
        taker.Type(new string('p', PtyHostProtocol.MaxOutputChunk - 1) + "k");
        await HostHasInputAsync(client);
        await StaysAtAsync(taker, OutputOnly + RingRoom.InputAllowance);

        // How much of it a console accepts while the host reads that little differs by machine. Once the program has its end, all of
        // it was accepted.
        taker.Store();
        await SaidAsync("k");
        var held = taker.StoreNoMore() + OutputOnly;
        await StaysAtAsync(taker, held);

        taker.Type("k");

        await StaysAtAsync(taker, held + RingRoom.InputAllowance);
    }

    /// <summary>
    /// A paste longer than the terminal accepts while its output is held up. A key after it does not overtake it, and both go through
    /// once the output is stored. The key uses up nothing of the reserve before its turn comes.
    /// </summary>
    [Fact]
    public async Task AKeyBehindAPasteTheTerminalHasNotAccepted_WaitsBehindIt_AndIsNotLost()
    {
        const int Paste = 2_000_000;
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        var taker = await HeldUpAsync(client, PasteReader(Paste));

        taker.Type(new string('p', Paste));
        await StaysAtAsync(taker, OutputOnly + RingRoom.InputAllowance);
        taker.Type("k");
        await HostHasInputAsync(client);
        // A Unix terminal takes some ten thousand characters that nobody reads, so the key's turn cannot have come. A Windows
        // console has no such limit to rely on (790,000 were the most measured): one that takes all of the paste takes the key too.
        if (OperatingSystem.IsWindows()) Assert.InRange(taker.Read, OutputOnly + RingRoom.InputAllowance, OutputOnly + 2 * RingRoom.InputAllowance);
        else await StaysAtAsync(taker, OutputOnly + RingRoom.InputAllowance);

        File.WriteAllText(In("read"), "");
        taker.Store();
        await SaidAsync("k");
        Assert.Equal($"{Paste}", SharedFile.ReadAllText(In("k")));
    }

    /// <summary>
    /// A key held down for longer than the reserve lasts. Whatever the program does not get at once it gets in order as soon as the
    /// output is stored, and until then the host stays inside its ring.
    /// </summary>
    [Fact]
    public async Task KeysPastTheReserve_WaitInOrder_AndNoneIsLost()
    {
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        var taker = await HeldUpAsync(client, Program(), reserveUsed: true);
        var typed = new string('k', RingRoom.InputReserve / RingRoom.InputAllowance);

        foreach (var key in string.Concat(Enumerable.Range(0, 60).Select(i => $"{i:D2}")) + new string('r', 200) + "end\r")
        {
            typed += key;
            taker.Type(key.ToString());
        }

        await StaysAtAsync(taker, Ring);
        taker.Store();
        await SaidAsync("typed");
        Assert.Equal(typed.TrimEnd('\r'), SharedFile.ReadAllText(In("typed")));
    }

    // ── everything else, with the reserve full and used up ──

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewSize_IsPassedOn_AndHoldsNothingUp(bool reserveUsed)
    {
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        var taker = await HeldUpAsync(client, Program(), reserveUsed);

        taker.Resize();

        // On Windows the program sees it when its console goes on.
        if (!OperatingSystem.IsWindows()) await SaidAsync("resized");
        Assert.Single(await client.ListAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        taker.Store();
        await SaidAsync("resized");
    }

    /// <summary>On Windows closing a pseudoconsole waits until its output was read, so a host that does not read would hang there.</summary>
    [Theory]
    [InlineData("kill", false)]
    [InlineData("kill", true)]
    [InlineData("close", false)]
    [InlineData("close", true)]
    public async Task ItCanBeEnded(string how, bool reserveUsed)
    {
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        var taker = await HeldUpAsync(client, Program(), reserveUsed);

        if (how == "kill") await client.KillAsync(taker.Session, tree: true, TimeSpan.FromSeconds(1), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        else Close(client, taker.Session);

        await UntilAsync(() => Task.FromResult(!PtyHostTests.IsAlive(taker.Pid)), () => "the program to end");
        if (how == "close") await UntilAsync(() => Task.FromResult(HostLog().Contains($"session {taker.Session} closed{Environment.NewLine}")), () => "the host to be done with closing the terminal");
        else
        {
            taker.Store();
            await taker.Ended.WaitAsync(TestTimeouts.Hang);
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProgramThatEndsWhileItIsHeldUp_IsReadToItsLastByte(bool reserveUsed)
    {
        Skip.If(OperatingSystem.IsWindows(), "how much a terminal holds by itself is only known on Unix");
        var fill = reserveUsed ? Ring : OutputOnly;
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        // The last bytes go into the terminal, which has room for them, while the host is full.
        var taker = await HeldUpAsync(client, PtyHostTests.Shell(
            $"stty -opost -echo; head -c {fill} /dev/zero | tr '\\0' x; while [ ! -e '{In("last")}' ]; do sleep 0.05; done; printf LAST; : > '{In("done")}'"), reserveUsed);
        File.WriteAllText(In("last"), "");
        await SaidAsync("done");
        await UntilAsync(() => Task.FromResult(!PtyHostTests.IsAlive(taker.Pid)), () => "the program to end");
        await Task.Delay(ExitDrain.Quiet + TimeSpan.FromSeconds(1));
        Assert.Equal(fill, taker.Read);

        taker.Store();

        await taker.Ended.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(fill + 4, taker.Text.Length);
        Assert.EndsWith("LAST", taker.Text);
    }

    // ── what an acknowledgement is for ──

    /// <summary>
    /// Another session server takes over, after a live upgrade or a crash. It goes on where the output stored by the first ends,
    /// which had read much more: nothing is missing and nothing comes twice.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASuccessor_GoesOnExactlyWhereTheStoredOutputEnds(bool reserveUsed)
    {
        const int lines = 40_000;
        await using var first = await StartHostAsync("--longest-wait-ms", NoLimit);
        var before = await HeldUpAsync(first, Program(lines), reserveUsed);
        const int stored = 300_000;
        first.SendControl(new JsonObject { ["op"] = "ack", ["session"] = before.Session, ["offset"] = stored });
        await ReadsToAsync(before, stored + OutputOnly);
        await before.StopAsync();
        await using var second = await ConnectAsync();

        var after = new Taker(await second.AttachAsync(before.Session, stored, before.Pid, CancellationToken.None), stores: true);

        await SaidAsync("done");
        await UntilAsync(() => Task.FromResult(after.Text.Contains($"line-{lines:D9}")), () => $"line {lines}");
        // Only ASCII is written, so a byte is a character.
        Assert.Equal(Enumerable.Range(1, lines), Lines(before.Text[..stored] + after.Text));
    }

    [Fact]
    public async Task ATerminalThatIsHeldUp_DoesNotHoldUpAnother()
    {
        const int lines = 40_000;
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        var held = await HeldUpAsync(client, PtyHostTests.Shell(OperatingSystem.IsWindows() ? "while ($true) { [Console]::Out.WriteLine('x' * 70) }" : "yes"));

        var other = new Taker(await client.SpawnAsync(Program(lines), CancellationToken.None), stores: true);

        await UntilAsync(() => Task.FromResult(other.Text.Contains($"line-{lines:D9}")), () => $"line {lines} of the other terminal");
        Assert.Equal(Enumerable.Range(1, lines), Lines(other.Text));
        Assert.Equal(OutputOnly, held.Read);
    }

    [Fact]
    public async Task AnAcknowledgementThatCannotBeRight_IsIgnored_AndLoggedOnce()
    {
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        var taker = await HeldUpAsync(client, Program());
        void Ack(long offset) => client.SendControl(new JsonObject { ["op"] = "ack", ["session"] = taker.Session, ["offset"] = offset });

        Ack(OutputOnly + 1);
        Ack(1L << 40);
        Ack(-1);

        await StaysAtAsync(taker, OutputOnly);
        Assert.Equal(2, HostLog().Split("ignored an acknowledgement").Length);

        Ack(1000);
        await StaysAtAsync(taker, OutputOnly + 1000);
    }

    /// <summary>A session server that is attached and never says that it stored anything does not stop a program for ever.</summary>
    [Fact]
    public async Task WithoutAnyAcknowledgement_TheProgramRunsOnAfterTheLimit()
    {
        await using var client = await StartHostAsync("--longest-wait-ms", "300");

        _ = new Taker(await client.SpawnAsync(Program(lines: 40_000), CancellationToken.None));

        await SaidAsync("done");
        Assert.Contains("the program runs on", HostLog());
    }

    /// <summary>
    /// A host from before acknowledgements sends what the pipe takes, whatever is stored. What waits here is bounded by reading on
    /// without the window.
    /// </summary>
    [Fact]
    public async Task FromAHostThatKnowsNoAcknowledgements_OnlySoMuchIsLeftWaiting()
    {
        await using var client = await StartHostAsync("--advertise-features", string.Join(',', PtyHostProtocol.Features.All.Except([PtyHostProtocol.Features.Ack])));
        var connection = await client.SpawnAsync(Program(), CancellationToken.None);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Overfull = () =>
        {
            asked.TrySetResult();
            return true;
        };

        // Nothing is read, as by a reader that waits for its window.
        await asked.Task.WaitAsync(TestTimeouts.Hang);

        connection.Stored(); // says nothing to such a host, and does no harm
        Assert.Single(await client.ListAsync(CancellationToken.None));
    }

    /// <summary>
    /// A chat that waits for its secrets is not read at all, and may never be. What such a host sends meanwhile does not pile up
    /// here: it is given up, and counted as missing where it was.
    /// </summary>
    [Fact]
    public async Task WhileNothingMayBeRead_WhatWaitsIsGivenUpPastTheLimit_AndSaidToBeMissing()
    {
        await using var client = await StartHostAsync();
        var connection = new HostPtyConnection(client, session: 999, pid: 0, wanted: 0, start: 0) { ReadingWaits = true, Overfull = () => throw new InvalidOperationException("asked to read") };
        var chunk = new byte[1024 * 1024];
        var sent = 0L;
        while (sent <= HostPtyConnection.MostQueued)
        {
            connection.Deliver(sent, chunk);
            sent += chunk.Length;
        }
        connection.Deliver(sent, "end"u8.ToArray());
        connection.ReadingWaits = false;

        var buffer = new byte[16];
        Assert.Equal(3, await connection.ReaderStream.ReadAsync(buffer).AsTask().WaitAsync(TestTimeouts.Hang));
        Assert.Equal((sent, sent + 3), (connection.TakeLost(), connection.Consumed));
    }

    // ── what the screen shows ──

    /// <summary>
    /// The window lags, so the terminal's output waits here, a question at its end, and the screen stands still at an earlier line.
    /// What it shows then is no answer to whether the shell is at its prompt: a command would be typed into the question.
    /// </summary>
    [Fact]
    public async Task WhileOutputWaitsBehindTheWindow_TheShellIsNotTakenToBeAtItsPrompt()
    {
        const string question = "Overwrite it? [y/N] ";
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        var connection = await client.SpawnAsync(PtyHostTests.Shell(OperatingSystem.IsWindows()
            ? $$"""
                while (-not [IO.File]::Exists('{{In("go")}}')) { Start-Sleep -Milliseconds 20 };
                $rest = 'x' * 60;
                for ($i = 1; $i -le 15000; $i++) { [Console]::Out.WriteLine('line-' + $i.ToString('D9') + ' ' + $rest) };
                [Console]::Out.Write('{{question}}'); [IO.File]::WriteAllText('{{In("done")}}', ''); Start-Sleep 3600;
                """.ReplaceLineEndings(" ")
            : $"while [ ! -e '{In("go")}' ]; do sleep 0.05; done; rest=$(head -c 60 /dev/zero | tr '\\0' x); " +
              $"awk -v rest=$rest 'BEGIN {{ for (i = 1; i <= 15000; i++) printf \"line-%09d %s\\n\", i, rest }}'; " +
              $"printf '{question}'; : > '{In("done")}'; while :; do sleep 0.05; done"), CancellationToken.None);
        await using var window = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(Stream.Null) { AutoFlush = true });
        using var shell = new ManagedProcess(new ProcessModel
        {
            Id = "p-lags", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "bash", Name = "bash", StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, connection, onExited: null)
        {
            // The output comes while the kernel is asked, after the first look at what waits.
            ShellTtyReader = _ =>
            {
                File.WriteAllText(In("go"), "");
                Assert.True(SpinWait.SpinUntil(() => Said("done"), TestTimeouts.Hang), "the program did not finish its output");
                return new ShellTty(true, "bash", OwnForeground: true, WaitsForInput: true);
            },
        };
        shell.AttachAndStartReading(window);
        Assert.True(shell.AckOutput(window, 0));
        await UntilAsync(() => Task.FromResult(!connection.HoldsUndrawn), () => "the start to be drawn");

        // A look that finds the shell's own first output waiting ends before it asks the kernel, and the program has not begun: look again.
        await UntilAsync(() =>
        {
            Assert.Equal(ShellPromptState.Busy, shell.ShellPrompt());
            return Task.FromResult(Said("go"));
        }, () => "a look that asks the kernel");
        // And it stays here, as long as the window lags.
        await UntilAsync(() => Task.FromResult(connection.HoldsUndrawn), () => "output to wait");
        Assert.Equal(ShellPromptState.Busy, shell.ShellPrompt());
        Assert.Equal(InputOutcome.NotAtPrompt, TerminalInputWriter.Precheck(shell, InputPolicy.ShellResumeNow)?.Reason);

        await UntilAsync(() =>
        {
            shell.AckOutput(window, Ring);
            return Task.FromResult(shell.ShellPrompt() == ShellPromptState.Question);
        }, () => $"the question; the shell is {shell.ShellPrompt()}");
    }
}
