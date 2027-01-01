using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.PtyHosting;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A program on a terminal asks the terminal for its size. ncurses (htop) believes COLUMNS and LINES over the terminal for
/// as long as it runs, so a terminal that set them to its first size left such a program drawing for that size after every
/// resize. Real programs, started through the daemon, with a daemon that has both variables itself: they reach a program
/// unless the start really leaves them out, and not only the dictionary it is given.
/// </summary>
[Trait("Category", "Integration")]
[Collection("ProcessEnvironment")] // sets COLUMNS and LINES
public sealed partial class TerminalSizeVariablesTests : IAsyncLifetime
{
    private const string Python = "/usr/bin/python3";

    /// <summary>Says its size, and says it again once it was resized. get_terminal_size believes the variables first, as ncurses does.</summary>
    private const string SaysItsSize = """
        import os, shutil, signal
        def say(when):
            print(when, *shutil.get_terminal_size(), os.environ.get('COLUMNS', 'unset'), os.environ.get('LINES', 'unset'), 'end', flush=True)
        signal.pthread_sigmask(signal.SIG_BLOCK, {signal.SIGWINCH})
        say('first')
        signal.sigwait({signal.SIGWINCH})
        say('resized')
        """;

    private readonly ShortSocketDir _temp = ShortSocketDir.Create("termsize");
    private readonly string? _columns = Environment.GetEnvironmentVariable("COLUMNS");
    private readonly string? _lines = Environment.GetEnvironmentVariable("LINES");
    private readonly BeagleTerm.SessionServer.SessionServer _server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
    private readonly SessionManagerInstance _sm = new(Guid.NewGuid().ToString("N"), "client-1");
    private DaemonWireClient _window = null!;

    public async Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable("COLUMNS", "211");
        Environment.SetEnvironmentVariable("LINES", "77");
        _server.ManagerRegistryForTest.TryAddUnindexed(_sm);
        _window = await DaemonWireClient.ConnectAsync(_server);
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("COLUMNS", _columns);
        Environment.SetEnvironmentVariable("LINES", _lines);
        await _window.DisposeAsync();
        await _server.DisposeAsync();
        await PtyHostRouting.ResetForTestsAsync();
        _temp.Dispose();
    }

    private void UseHost()
    {
        var root = Path.Combine(_temp.Path, "r");
        Directory.CreateDirectory(root);
        PtyHostRouting.Configure(PtyHostTests.NewOptions(root));
    }

    [SkippableTheory]
    [InlineData("process", false)]
    [InlineData("process", true)]
    [InlineData("session", false)]
    [InlineData("session", true)]
    public async Task AProgramOnATerminal_FollowsAResize(string kind, bool inTheHost)
    {
        SkipWithoutPython();
        if (inTheHost) UseHost();

        var id = await StartAsync(kind, Python, ["-Ic", SaysItsSize]);
        Assert.Equal("first 160 40 unset unset", await SaidAsync(kind, id, "first"));

        var resized = await _window.RequestAsync($"{kind}.resize", IdOf(kind, id, new() { ["cols"] = 90, ["rows"] = 30 }));
        Assert.True(resized.TryGetProperty("result", out _), resized.GetRawText());
        Assert.Equal("resized 90 30 unset unset", await SaidAsync(kind, id, "resized"));
    }

    [SkippableTheory]
    [InlineData("process", false)]
    [InlineData("process", true)]
    [InlineData("session", false)]
    [InlineData("session", true)]
    public async Task OnWindows_AProgramOnATerminal_HasNeitherVariable(string kind, bool inTheHost)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "cmd.exe says the variables");
        if (inTheHost) UseHost();

        // cmd leaves the name of a variable that is not there as it was written.
        var id = await StartAsync(kind, "cmd.exe", ["/d", "/c", "echo", "first", "%COLUMNS%", "%LINES%", "end"]);
        Assert.Equal("first %COLUMNS% %LINES%", await SaidAsync(kind, id, "first"));
    }

    [SkippableFact]
    public async Task ASizeTheUserSetForTheSession_ReachesTheProgram()
    {
        SkipWithoutPython();
        _sm.SetEnvironmentVariable("COLUMNS", "100");

        var id = await StartAsync("process", Python, ["-Ic", SaysItsSize]);

        Assert.Equal("first 100 40 100 unset", await SaidAsync("process", id, "first"));
    }

    [SkippableFact]
    public async Task AProgramOnPipes_IsToldTheSize_BecauseItHasNoTerminalToAsk()
    {
        SkipWithoutPython();

        var id = await StartAsync("process", Python, ["-Ic", SaysItsSize], usePty: false);

        Assert.Equal("first 160 40 160 40", await SaidAsync("process", id, "first"));
    }

    private static void SkipWithoutPython() =>
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists(Python), "python3 says the size");

    private static Dictionary<string, object> IdOf(string kind, string id, Dictionary<string, object> parameters)
    {
        parameters[$"{kind}Id"] = id;
        return parameters;
    }

    private async Task<string> StartAsync(string kind, string command, string[] args, bool usePty = true)
    {
        var reply = kind == "process"
            ? await _window.RequestAsync("process.spawn", new { sessionManagerId = _sm.Id, command, args, cols = 160, rows = 40, usePty })
            : await _window.RequestAsync("session.create", new { command, args, cols = 160, rows = 40 });
        Assert.True(reply.TryGetProperty("result", out var result), reply.GetRawText());
        return result.GetProperty($"{kind}Id").GetString()!;
    }

    /// <summary>The line that starts with <paramref name="word"/>, without its "end".</summary>
    private async Task<string> SaidAsync(string kind, string id, string word)
    {
        string Output() => string.Concat(_window.Notifications()
            .Where(n => DaemonWireClient.MethodOf(n) == (kind == "process" ? "process.output" : "output"))
            .Select(n => n.GetProperty("params"))
            .Where(p => p.GetProperty($"{kind}Id").GetString() == id)
            .Select(p => Encoding.UTF8.GetString(Convert.FromBase64String(p.GetProperty("data").GetString()!))));

        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (true)
        {
            var output = Output();
            if (Line().Matches(output).FirstOrDefault(m => m.Groups[1].Value.StartsWith(word + " ", StringComparison.Ordinal)) is { } line)
                return line.Groups[1].Value;
            Assert.True(DateTime.UtcNow < until, $"the program never said '{word}'; it said: {output}");
            await Task.Delay(20);
        }
    }

    [GeneratedRegex(@"((?:first|resized) \S+ \S+(?: \S+ \S+)?) end")]
    private static partial Regex Line();
}
