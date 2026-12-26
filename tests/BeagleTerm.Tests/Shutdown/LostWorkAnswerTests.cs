using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// <see cref="LostWorkAnswer"/>: what a window is told after a restart of the computer, from the two files of
/// <c>tests/Statewalk/models/checked/restart-record.kdl</c>. The restart is SIMULATED: another boot identity.
/// </summary>
public sealed class LostWorkAnswerTests : IDisposable
{
    private static readonly BootIdentity Monday = new("boot-1", "s-1", DateTimeOffset.UnixEpoch);
    private static readonly BootIdentity Tuesday = new("boot-2", "s-2", DateTimeOffset.UnixEpoch.AddDays(1));
    private readonly TestTempDir _temp = TestTempDir.Create("lost-work");

    public void Dispose() => _temp.Dispose();

    private ShutdownLedger Ledger(string instance, BootIdentity boot) => new(_temp.File(ShutdownLedger.FileName), instance, boot: boot);
    private RestartRecord Record(string instance, BootIdentity boot, ShutdownLedger ledger) =>
        new(_temp.File(RestartRecord.FileName), id => ledger.Peek(id) is { ComputerRestarted: false }, _ => false, instanceId: instance, boot: boot);

    private void Ran(Dictionary<string, RestartEntry> work, string? orderly = null, LedgerTerminal? chat = null)
    {
        var ledger = Ledger("old", Monday);
        Record("old", Monday, ledger).Write(work);
        if (orderly is not null)
            ledger.Record(orderly, [.. work.Keys.Select(id => id == chat?.ProcessId ? chat : new LedgerTerminal(id, ActivityClassifier.Working, null, "npm test"))]);
    }

    private JsonElement Told(string id, BootIdentity now, bool autoRestart = true)
    {
        var ledger = Ledger("new", now);
        ledger.AutoRestart = autoRestart;
        return JsonSerializer.SerializeToElement(LostWorkAnswer.For(id, ledger, Record("new", now, ledger)));
    }

    private static RestartEntry Shell(string? folder, params string[] running) =>
        new() { Started = RestartCommandLine.Of(["bash"]), Shell = true, Folder = folder, StartedIn = "/", Running = running.Length > 0 ? RestartCommandLine.Of(running) : null };
    private static RestartEntry Command(params string[] argv) => new() { Started = RestartCommandLine.Of(argv), Running = RestartCommandLine.Of(argv) };

    [Theory]
    [InlineData(null)]
    [InlineData("stop")]
    [InlineData("replace")]
    public void AfterARestartOfTheComputer_AShellReopens_AndACommandOnlyAsks_WhateverTheLedgerHolds(string? orderly)
    {
        Ran(new() { ["shell"] = Shell(_temp.Path, "npm", "run", "dev"), ["command"] = Command("npm", "test") }, orderly);

        var shell = Told("shell", Tuesday);
        Assert.True(shell.GetProperty("restart").GetBoolean());
        Assert.False(shell.GetProperty("continue").GetBoolean());
        Assert.Equal(_temp.Path, shell.GetProperty("cwd").GetString());
        var gone = shell.GetProperty("gone");
        Assert.Equal(LossCauses.Machine, gone.GetProperty("cause").GetString());
        Assert.Equal(Tuesday.At, gone.GetProperty("at").GetDateTimeOffset());
        Assert.Equal("npm run dev", gone.GetProperty("program").GetProperty("line").GetString());

        var command = Told("command", Tuesday);
        Assert.False(command.GetProperty("restart").GetBoolean());
        Assert.False(command.GetProperty("gone").GetProperty("shell").GetBoolean());
    }

    /// <summary>A <c>/claude</c> chat is a program without a screen: named by the record, and the ledger's to answer for.</summary>
    [Fact]
    public void AChat_ComesBackAsItsConversation_AfterAnOrderlyRestartOfTheComputer()
    {
        var chat = Command("claude") with { Chat = true, Folder = "/", Conversation = "claude:1" };
        Ran(new() { ["chat"] = chat }, "stop", new LedgerTerminal("chat", ActivityClassifier.Idle, "claude", "claude") { Chat = true, Resumable = true });

        var told = Told("chat", Tuesday);
        Assert.True(told.GetProperty("restart").GetBoolean());
        Assert.True(told.GetProperty("ready").GetBoolean());
        Assert.False(told.TryGetProperty("gone", out _));
    }

    [Fact]
    public void AChat_AfterAPowerCut_IsNotOfferedAsACommand()
    {
        Ran(new() { ["chat"] = Command("claude") with { Chat = true, Folder = "/" } });
        Assert.Equal(JsonValueKind.Null, Told("chat", Tuesday).ValueKind);
    }

    [Fact]
    public void WithAutoRestartOff_AShellWaitsForAPress()
    {
        Ran(new() { ["shell"] = Shell(_temp.Path) });
        var told = Told("shell", Tuesday, autoRestart: false);
        Assert.False(told.GetProperty("restart").GetBoolean());
        Assert.Equal("there", told.GetProperty("gone").GetProperty("folder").GetString());
    }

    [Fact]
    public void AFolderOfAnotherSystem_IsNotCalledGone() => Assert.Equal("unknown", LostWorkAnswer.Look("home/x"));

    /// <summary>On the pool, a look waited behind whatever a busy server had queued, and a folder that is there was called unreachable.</summary>
    [Fact]
    public void ALookAtAFolder_DoesNotWaitForThePool()
    {
        bool? onPool = null;
        var folders = LostWorkAnswer.LookAt([_temp.Path], folder =>
        {
            onPool = Thread.CurrentThread.IsThreadPoolThread;
            return LostWorkAnswer.Look(folder);
        });
        Assert.False(onPool);
        Assert.Equal("there", folders[_temp.Path]);
    }

    [Fact]
    public void FoldersThatDoNotAnswer_HoldOneThreadEach_AndNeverMoreThanTheMost()
    {
        using var shareAnswers = new ManualResetEventSlim();
        var begun = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var looks = new FolderLooks(most: 2, wait: TimeSpan.FromMilliseconds(100));
        string Hangs(string folder)
        {
            begun.Enqueue(folder);
            shareAnswers.Wait(TestTimeouts.Hang);
            return "there";
        }
        try
        {
            for (var asked = 0; asked < 3; asked++)
                Assert.All(looks.At(["a", "b", "c", "d"], Hangs).Values, said => Assert.Equal("unreachable", said));
            Assert.True(SpinWait.SpinUntil(() => begun.Count >= 2, TestTimeouts.Hang));
        }
        finally { shareAnswers.Set(); }
        Assert.True(SpinWait.SpinUntil(() => looks.At(["c"], _ => "gone")["c"] == "gone", TestTimeouts.Hang));
        Assert.Equal(["a", "b"], begun.Order());
    }

    [Fact]
    public void AnAnnouncedReplace_IsTheLedgersAsBefore()
    {
        Ran(new() { ["command"] = Command("npm", "test") }, "replace");
        var told = Told("command", Monday);
        Assert.False(told.GetProperty("restart").GetBoolean()); // a command never runs again by itself
        Assert.False(told.TryGetProperty("gone", out _));
    }

    [Fact]
    public void ACrashOfTheServerAlone_IsToldAsBefore()
    {
        Ran(new() { ["shell"] = Shell(_temp.Path) });
        Assert.Equal(JsonValueKind.Null, Told("shell", Monday).ValueKind);
    }

    [Fact]
    public void ASignOut_IsNotCalledARestart_AndAShellStillReopens()
    {
        Ran(new() { ["shell"] = Shell(_temp.Path) });
        var told = Told("shell", Monday with { Session = "s-9" });
        Assert.True(told.GetProperty("restart").GetBoolean());
        Assert.Equal(LossCauses.Unknown, told.GetProperty("gone").GetProperty("cause").GetString());
        Assert.Equal(JsonValueKind.Null, told.GetProperty("gone").GetProperty("at").ValueKind);
    }

    [Fact]
    public void AShellWhoseFolderIsNotThere_IsNotReopened_AndSaysWhich()
    {
        Ran(new() { ["gone"] = Shell(_temp.File("was-here")), ["unknown"] = Shell(null) });
        foreach (var id in new[] { "gone", "unknown" })
        {
            var told = Told(id, Tuesday);
            Assert.False(told.GetProperty("restart").GetBoolean());
            Assert.Equal(id, told.GetProperty("gone").GetProperty("folder").GetString());
        }
    }

    [Theory]
    [InlineData("bash", "echo 'a b' '$HOME'", "echo", "a b", "$HOME")]
    [InlineData("pwsh.exe", "echo 'it''s'", "echo", "it's")]
    [InlineData("pwsh", "tool 'a,b'", "tool", "a,b")]
    [InlineData("bash", "tool a,b", "tool", "a,b")]
    [InlineData("powershell", "& 'C:\\Program Files\\x.exe' -v", "C:\\Program Files\\x.exe", "-v")]
    [InlineData("cmd.exe", "type \"a b.txt\"", "type", "a b.txt")]
    [InlineData("cmd", null, "echo", "%PATH%")]
    [InlineData("cmd", null, "echo", "a&b")]
    public void TheLine_IsWrittenForItsShell_OrNotAtAll(string shell, string? line, params string[] argv) =>
        Assert.Equal(line, LostWorkAnswer.LineFor(shell, argv));

    [Fact]
    public void AWithheldCommand_IsNamedWithoutALine()
    {
        Ran(new() { ["shell"] = Shell(_temp.Path, "deploy", "--password", "x") });
        var program = Told("shell", Tuesday).GetProperty("gone").GetProperty("program");
        Assert.Equal("deploy", program.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, program.GetProperty("line").ValueKind);
        Assert.True(program.GetProperty("withheld").GetBoolean());
    }
}
