using System.Text;
using System.Text.Json;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A real program on a real terminal that ends without reading what was typed: the window that typed it gets it back
/// from the daemon, once, and never what the terminal was hiding. The rules by themselves are <c>UnreadTypingTests</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class UnreadTypingDaemonTests
{
    private const string Me = "block-1";

    private static void SkipUnlessLinux() =>
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "unread keys can be read back on Linux only");

    private sealed class Rig : IAsyncDisposable
    {
        public readonly Daemon Server = Daemon.CreateIsolatedForTests();
        public DaemonWireClient Window = null!;
        private string _sessionManagerId = "";

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Window = await DaemonWireClient.ConnectAsync(rig.Server);
            await Ok(rig.Window, "surface.list", new { window = true });
            rig._sessionManagerId = (await Ok(rig.Window, "sm.connect", new { connectionKind = "local" }))
                .GetProperty("sessionManagerId").GetString()!;
            return rig;
        }

        /// <summary>Runs a bash script on a terminal and waits for the word it prints when it is ready.</summary>
        public Task<string> RunAsync(string script) => RunAsync("bash", "--norc", "--noprofile", "-c", script);

        public async Task<string> RunAsync(string command, params string[] args)
        {
            var processId = (await Ok(Window, "process.spawn", new
            {
                sessionManagerId = _sessionManagerId, command, args, cols = 80, rows = 24,
            })).GetProperty("processId").GetString()!;
            await ShownAsync(processId, "ready");
            return processId;
        }

        /// <summary>Waits until the terminal has shown <paramref name="text"/>.</summary>
        public async Task ShownAsync(string processId, string text)
        {
            var seen = new StringBuilder();
            while (!seen.ToString().Contains(text, StringComparison.Ordinal))
            {
                var frame = await Window.WaitForNotificationAsync("process.output",
                    match: f => f.GetProperty("params").GetProperty("processId").GetString() == processId);
                seen.Append(Encoding.UTF8.GetString(Convert.FromBase64String(frame.GetProperty("params").GetProperty("data").GetString()!)));
            }
        }

        public Task<JsonElement> TypeAsync(string processId, string keys, string? typist = Me, DaemonWireClient? from = null) =>
            (from ?? Window).RequestAsync("process.input", typist is null
                ? new { processId, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(keys)) }
                : new { processId, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(keys)), typist });

        /// <summary>Everything the terminal has shown.</summary>
        public string OutputOf(string processId) => string.Concat(Window.Notifications()
            .Where(n => n.GetProperty("method").GetString() == "process.output"
                && n.GetProperty("params").GetProperty("processId").GetString() == processId)
            .Select(n => Encoding.UTF8.GetString(Convert.FromBase64String(n.GetProperty("params").GetProperty("data").GetString()!))));

        public Task ExitedAsync(string processId) => Window.WaitForNotificationAsync("process.exited",
            match: f => f.GetProperty("params").GetProperty("processId").GetString() == processId);

        public async Task<string> TakeAsync(string processId, string typist = Me, DaemonWireClient? from = null) =>
            (await AskAsync(processId, typist, from)).Text;

        public async Task<(string Text, bool Withheld)> AskAsync(string processId, string typist = Me, DaemonWireClient? from = null)
        {
            var reply = await Ok(from ?? Window, "process.takeUnread", new { processId, typist });
            Assert.Equal(["processId", "text", "withheld"], reply.EnumerateObject().Select(p => p.Name));
            return (reply.GetProperty("text").GetString()!, reply.GetProperty("withheld").GetBoolean());
        }

        public static async Task<JsonElement> Ok(DaemonWireClient client, string method, object parameters)
        {
            var reply = await client.RequestAsync(method, parameters);
            Assert.False(reply.TryGetProperty("error", out var error), $"{method}: {error}");
            return reply.GetProperty("result");
        }

        public async ValueTask DisposeAsync()
        {
            await Window.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    [SkippableTheory]
    [InlineData("echo next\r", "echo next\n")]
    [InlineData("echo ne", "echo ne")]
    [InlineData("echoo\x7f hi\x7f\x7fyo\recho two", "echo yo\necho two")]
    [InlineData("caf\u00e9\r", "caf\u00e9\n")]
    public async Task WhatTheProgramNeverRead_ComesBackOnce(string typed, string back)
    {
        SkipUnlessLinux();
        await using var rig = await Rig.StartAsync();
        var id = await rig.RunAsync("echo ready; sleep 1");
        await rig.TypeAsync(id, typed);
        await rig.ExitedAsync(id);

        Assert.Equal("", await rig.TakeAsync(id, "block-2"));
        Assert.Equal((back, false), await rig.AskAsync(id));
        Assert.Equal("", await rig.TakeAsync(id));
    }

    [SkippableFact]
    public async Task WhatTheProgramRead_DoesNotComeBack()
    {
        SkipUnlessLinux();
        await using var rig = await Rig.StartAsync();
        var id = await rig.RunAsync("echo ready; read -r line; echo got; sleep 0.5");
        await rig.TypeAsync(id, "answer\r");
        await rig.TypeAsync(id, "echo next\r");
        await rig.ExitedAsync(id);

        Assert.Equal("echo next\n", await rig.TakeAsync(id));
    }

    /// <summary>
    /// A password must not land in the command box: the program turns echo off and exits without reading. It ends once its
    /// terminal holds the line: a line typed after its end was never hidden, and comes back on purpose.
    /// </summary>
    [SkippableTheory]
    [InlineData("stty -echo; echo ready; until read -t 0; do sleep 0.02; done")]
    [InlineData("stty -echo; echo ready; until read -t 0; do sleep 0.02; done; stty echo")]
    [InlineData("stty raw -echo; echo ready; until read -t 0; do sleep 0.02; done; stty sane")]
    [InlineData("printf '\\033[?1049h'; echo ready; until read -t 0; do sleep 0.02; done; printf '\\033[?1049l'")]
    public async Task WhatWasHidden_NeverComesBack(string script)
    {
        SkipUnlessLinux();
        await using var rig = await Rig.StartAsync();
        var id = await rig.RunAsync(script);
        await rig.TypeAsync(id, "hunter2\r");
        await rig.ExitedAsync(id);

        Assert.Equal(("", true), await rig.AskAsync(id));
    }

    /// <summary>Echo is off when the program ends, and the keys come after that.</summary>
    [SkippableFact]
    public async Task KeysAfterAProgramThatLeftEchoOff_NeverComeBack()
    {
        SkipUnlessLinux();
        await using var rig = await Rig.StartAsync();
        var id = await rig.RunAsync("stty -echo; echo ready");
        await rig.ExitedAsync(id);
        await rig.TypeAsync(id, "hunter2\r");

        Assert.Equal(("", true), await rig.AskAsync(id));
    }

    /// <summary>
    /// A program that keeps switching echo off and on: reading the terminal before and after each key calls some lines
    /// shown that never showed, so only the output tells. None of the lines missing on the screen may come back. It ends
    /// once its terminal holds every key: a line typed after its end is refused, and comes back without being shown.
    /// </summary>
    [SkippableFact]
    public async Task ALineThatNeverShowed_NeverComesBack_WhileEchoKeepsSwitching()
    {
        SkipUnlessLinux();
        Skip.IfNot(File.Exists("/usr/bin/python3"), "needs python3 to switch echo fast enough");
        const string switching =
            "import fcntl,struct,termios\n" +
            "a=termios.tcgetattr(0);b=a[:3]+[a[3]&~termios.ECHO]+a[4:]\n" +
            "print('ready',flush=True)\n" +
            "while struct.unpack('i',fcntl.ioctl(0,termios.FIONREAD,b'1234'))[0]<LENGTH:\n" +
            " termios.tcsetattr(0,termios.TCSANOW,b);termios.tcsetattr(0,termios.TCSANOW,a)\n";
        await using var rig = await Rig.StartAsync();
        var neverShown = 0;
        for (var round = 0; round < 30; round++)
        {
            string[] typed = [$"r{round}one", $"r{round}two", $"r{round}three"];
            var script = switching.Replace("LENGTH", typed.Sum(line => line.Length + 1).ToString());
            var id = await rig.RunAsync($"exec /usr/bin/python3 -S -c \"{script}\"");
            foreach (var line in typed)
                Assert.False((await rig.TypeAsync(id, line + "\r")).TryGetProperty("error", out var error), $"refused: {error}");
            await rig.ExitedAsync(id);
            var shown = rig.OutputOf(id);
            neverShown += typed.Count(line => !shown.Contains(line, StringComparison.Ordinal));
            foreach (var line in (await rig.TakeAsync(id)).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                Assert.Contains(line, typed);
                Assert.True(shown.Contains(line, StringComparison.Ordinal), "a line that never showed came back");
            }
        }
        Assert.True(neverShown > 0, "the program hid nothing, so this proves nothing");
    }

    [SkippableFact]
    public async Task KeysAfterTheEnd_AreRefusedAndComeBack()
    {
        SkipUnlessLinux();
        await using var rig = await Rig.StartAsync();
        var id = await rig.RunAsync("echo ready");
        await rig.ExitedAsync(id);
        var refused = await rig.TypeAsync(id, "echo next\r");

        Assert.True(refused.TryGetProperty("error", out var error));
        Assert.DoesNotContain("next", error.ToString());
        Assert.Equal("echo next\n", await rig.TakeAsync(id));
    }

    /// <summary>Numbered keys that were on their way when the program ended: each is kept, not only the first one refused.</summary>
    [SkippableFact]
    public async Task NumberedKeysThatArriveAsTheProgramEnds_AllComeBack()
    {
        SkipUnlessLinux();
        await using var rig = await Rig.StartAsync();
        using var ending = new ManualResetEventSlim();
        using var typed = new ManualResetEventSlim();
        var processes = rig.Server.ProcessHandlerForTests;
        var before = processes.ExitObserved;
        // The program has ended and its end is still to be told: the terminal can be asked for by its id until this returns.
        processes.ExitObserved = (id, code) =>
        {
            ending.Set();
            typed.Wait(TestTimeouts.Hang);
            before?.Invoke(id, code);
        };
        var id = await rig.RunAsync("echo ready");
        Assert.True(await Task.Run(() => ending.Wait(TestTimeouts.Hang)), "the program did not end");

        var codes = new List<string?>();
        try
        {
            foreach (var (key, seq) in new[] { ("echo n", 1), ("ex", 2), ("t", 3) })
                codes.Add((await rig.Window.RequestAsync("process.input", new
                {
                    processId = id, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(key)), typist = Me, typed = new { run = 1, seq },
                })).GetProperty("error").GetProperty("data").GetProperty("code").GetString());
        }
        finally { typed.Set(); }
        await rig.ExitedAsync(id);

        Assert.Equal(["process-exited", "process-exited", "process-exited"], codes);
        Assert.Equal("echo next", await rig.TakeAsync(id));
    }

    /// <summary>Windows says nothing about echo, so what was typed is told of and never handed out.</summary>
    [SkippableFact]
    public async Task KeysAfterTheEnd_OnWindows_AreToldOf_AndNotReturned()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "a terminal whose echo cannot be read");
        await using var rig = await Rig.StartAsync();
        var id = await rig.RunAsync("cmd.exe", "/c", "echo ready");
        await rig.ExitedAsync(id);
        var refused = await rig.TypeAsync(id, "echo next\r");

        Assert.True(refused.TryGetProperty("error", out var error));
        Assert.DoesNotContain("next", error.ToString());
        Assert.Equal(("", true), await rig.AskAsync(id));
        Assert.Equal(("", false), await rig.AskAsync(id));
    }

    /// <summary>A child still holds the terminal and reads the line after the program itself has ended.</summary>
    [SkippableFact]
    public async Task WhatAChildLeftRunningReads_DoesNotComeBack()
    {
        SkipUnlessLinux();
        await using var rig = await Rig.StartAsync();
        var id = await rig.RunAsync("(trap '' HUP TTIN; sleep 0.5; read -r line </dev/tty; sleep 0.5) & echo ready; sleep 0.2");
        await rig.TypeAsync(id, "echo next\r");
        await rig.ExitedAsync(id);

        var back = await rig.TakeAsync(id);
        // Read by the child, or left in the terminal because it was not allowed to read: never in part.
        Assert.True(back is "" or "echo next\n", "a line came back in part");
    }

    [SkippableFact]
    public async Task OnlyAWindow_GetsTypingBack()
    {
        SkipUnlessLinux();
        await using var rig = await Rig.StartAsync();
        await using var tool = await DaemonWireClient.ConnectAsync(rig.Server);
        var id = await rig.RunAsync("echo ready; sleep 1");
        await rig.TypeAsync(id, "echo next\r");
        await rig.ExitedAsync(id);

        Assert.Equal("", await rig.TakeAsync(id, from: tool));
        Assert.Equal("echo next\n", await rig.TakeAsync(id));
    }

    /// <summary>The text goes to the window that asks and nowhere else: not into anything the daemon keeps.</summary>
    [SkippableFact]
    public async Task ItIsWrittenNowhere()
    {
        SkipUnlessLinux();
        await using var rig = await Rig.StartAsync();
        const string secret = "zqx-never-kept";
        var id = await rig.RunAsync("stty -echo; echo ready");
        await rig.ExitedAsync(id);
        await rig.TypeAsync(id, secret + "\r");
        await rig.TakeAsync(id);

        foreach (var file in Directory.EnumerateFiles(rig.Server.IsolatedStateRootForTests!, "*", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.True(copy.ToArray().AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) < 0, $"found in {Path.GetFileName(file)}");
        }
        Assert.DoesNotContain(rig.Window.Notifications(), n => n.ToString().Contains(secret, StringComparison.Ordinal));
    }
}
