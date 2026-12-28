using System.Text;
using System.Text.Json;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A real program on a real terminal asks where the cursor is, and reads one answer whoever is there to give it. A pane that
/// <c>bctl term split</c> opens has no window at first, and one that attaches later is given the screen, which holds no
/// question. PowerShell 7.7 waited ten seconds for that answer and then showed characters at its prompt that nobody typed.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TerminalQuestionDaemonTests
{
    /// <summary>Asks behind three letters, and prints what it read up to the reply's last letter, or nothing after five seconds.</summary>
    private const string Asks = "stty raw -echo; printf 'abc\\033[6n'; IFS= read -rd R -t 5 a; printf '\\r\\nheard:%s;' \"${a#*[}\"; exec cat";

    [SkippableFact]
    public async Task AQuestionAskedBeforeAnyWindow_IsAnswered_AndNotAgainByTheWindowThatComes()
    {
        Skip.If(OperatingSystem.IsWindows() || !File.Exists("/bin/bash"), "the program that asks is a bash script");
        await using var daemon = Daemon.CreateIsolatedForTests();
        await using var window = await DaemonWireClient.ConnectAsync(daemon);
        await AskAsync(window, "surface.list", new { window = true });
        var sm = (await AskAsync(window, "sm.connect", new { connectionKind = "local" })).GetProperty("sessionManagerId").GetString();
        var first = (await AskAsync(window, "process.spawn", new { sessionManagerId = sm, cols = 80, rows = 24, command = "cat", usePty = true }))
            .GetProperty("processId").GetString();

        var pane = (await AskAsync(window, "pane.split", new { target = first, argv = new[] { "bash", "--norc", "--noprofile", "-c", Asks } }))
            .GetProperty("processId").GetString()!;
        Assert.True(daemon.ProcessHandlerForTests.TryGetLiveProcess(pane, out var process));
        await UntilAsync(() => process.Preview()?.Contains("abc") == true, "the program did not start");
        Assert.Null(process.AttachedClientId);

        // The window's block comes up a moment after the pane.
        await AskAsync(window, "process.attach", new { processId = pane, cols = 80, rows = 24 });
        await UntilAsync(() => process.Preview()?.Contains("heard:") == true, "the program did not go on");

        Assert.Contains("heard:1;4;", process.Preview());
        Assert.DoesNotContain("\x1b[6n", OutputOf(window, pane));
    }

    private static string OutputOf(DaemonWireClient window, string processId) => string.Concat(window.Notifications()
        .Where(n => n.GetProperty("method").GetString() == "process.output"
            && n.GetProperty("params").GetProperty("processId").GetString() == processId)
        .Select(n => Encoding.UTF8.GetString(Convert.FromBase64String(n.GetProperty("params").GetProperty("data").GetString()!))));

    private static async Task UntilAsync(Func<bool> done, string otherwise)
    {
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; !done(); await Task.Delay(10))
            Assert.True(DateTime.UtcNow < until, otherwise);
    }

    private static async Task<JsonElement> AskAsync(DaemonWireClient window, string method, object parameters)
    {
        var reply = await window.RequestAsync(method, parameters);
        Assert.False(reply.TryGetProperty("error", out var error), $"{method}: {error}");
        return reply.GetProperty("result");
    }
}
