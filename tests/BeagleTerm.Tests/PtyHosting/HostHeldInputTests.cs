using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using BeagleTerm.PtyHost;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.SessionServer.PtyHost;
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
        private volatile bool _stores;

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
            _stores = true;
            _connection.Stored();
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
                    lock (_text) _text.Write(buffer, 0, n);
                    if (_stores) _connection.Stored();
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

    [Fact]
    public async Task APaste_IsOneInput_HoweverLongItIs()
    {
        await using var client = await StartHostAsync("--longest-wait-ms", NoLimit);
        var taker = await HeldUpAsync(client, Program());

        // Several frames, the last one full.
        taker.Type(new string('p', 3 * PtyHostProtocol.MaxOutputChunk));

        await StaysAtAsync(taker, OutputOnly + RingRoom.InputAllowance);

        // And the key after it is another.
        taker.Type("k");

        await StaysAtAsync(taker, OutputOnly + 2 * RingRoom.InputAllowance);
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
        Assert.Equal(typed.TrimEnd('\r'), File.ReadAllText(In("typed")));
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
}
