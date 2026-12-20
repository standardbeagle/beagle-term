using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Web;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The window keeps the web host the user started running: one that died is started again with its own arguments, a
/// bounded number of times, and Settings is told why; one the user stopped stays stopped. Two hosts died and stayed
/// down for days because deploys only restarted a host that was running.
/// </summary>
public sealed class WebHostKeeperTests : IDisposable
{
    private static readonly string[] Args = ["--port", "5290", "--allow-host", "box.tail1.ts.net:8443"];
    private readonly string _dir = Directory.CreateTempSubdirectory("bt-webkeeper-").FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly List<IReadOnlyList<string>> _started = [];
    private (WebHostInfo?, string?) _answer = (new WebHostInfo(1, 5290, "http://127.0.0.1:5290/"), null);

    private string Info => Path.Combine(_dir, "web.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private WebHostKeeper Keeper(IReadOnlyList<string>? recorded = null) =>
        new(new WebHostControl(Info, Path.Combine(_dir, "web.sock")), recorded, _ => { }, _time, (args, _) =>
        {
            _started.Add(args);
            return Task.FromResult(_answer);
        });

    private void WriteInfo(int pid, string extra = "") => File.WriteAllText(Info,
        $"{{\"pid\":{pid},\"port\":5290,\"startedAt\":\"{DateTimeOffset.UtcNow:o}\",\"args\":[\"{string.Join("\",\"", Args)}\"]{extra}}}");

    private void Died(string extra = "") => WriteInfo(int.MaxValue, extra);   // no such process

    private async Task CheckAsync(WebHostKeeper keeper, Action? meanwhile = null)
    {
        var check = keeper.CheckAsync(CancellationToken.None);
        meanwhile?.Invoke();
        _time.Advance(WebHostKeeper.ConfirmAfter);
        await check.WaitAsync(Helpers.TestTimeouts.Hang);
    }

    [Fact]
    public async Task AHostThatDiedIsStartedAgainWithExactlyItsArguments()
    {
        Died(",\"ended\":\"it crashed (IOException); its log has the details\"");
        var keeper = Keeper();
        await CheckAsync(keeper);

        Assert.Equal(Args, Assert.Single(_started));
        Assert.Contains("it crashed (IOException)", keeper.Note!.Text);
        Assert.Contains("started again", keeper.Note.Text);
    }

    [Fact]
    public async Task AStoppedHostStaysStopped()
    {
        var keeper = Keeper();
        await CheckAsync(keeper);
        Assert.Empty(_started);
        Assert.Null(keeper.Note);
    }

    [Fact]
    public async Task AStopByHandThatHadToKillIsNotADeath()
    {
        Died();   // killed, and web.json not yet removed
        await CheckAsync(Keeper(), meanwhile: () => File.Delete(Info));
        Assert.Empty(_started);
    }

    [Fact]
    public async Task ItGivesUpAfterThreeStarts_SaysWhy_AndTriesAgainOnlyOnceSomeoneStartedIt()
    {
        _answer = (null, "port 5290 is taken");
        Died();
        var keeper = Keeper();
        for (var i = 0; i < 6; i++) await CheckAsync(keeper);

        Assert.Equal(WebHostKeeper.MaxStarts, _started.Count);
        Assert.Contains("not started again until you do", keeper.Note!.Text);
        Assert.Contains("port 5290 is taken", keeper.Note.Text);

        // Time alone does not bring it back.
        _time.Advance(WebHostKeeper.StartWindow);
        await CheckAsync(keeper);
        Assert.Equal(WebHostKeeper.MaxStarts, _started.Count);

        WriteInfo(Environment.ProcessId);   // the user started it
        await CheckAsync(keeper);
        Assert.Null(keeper.Note);
        Died();
        await CheckAsync(keeper);
        Assert.Equal(WebHostKeeper.MaxStarts + 1, _started.Count);
    }

    [Fact]
    public async Task AHostAnUpdateStoppedIsTriedAgainWhenItsFirstStartFails()
    {
        _answer = (null, "not yet");
        var keeper = Keeper(recorded: Args);
        await CheckAsync(keeper);
        _answer = (new WebHostInfo(1, 5290, "http://127.0.0.1:5290/"), null);
        await CheckAsync(keeper);
        await CheckAsync(keeper);   // started: no web.json here, so it reads as stopped and is left alone

        Assert.Equal(2, _started.Count);
        Assert.All(_started, a => Assert.Equal(Args, a));
    }

    [Fact]
    public void AHostThatEndsByItselfLeavesItsReason_AndAStoppedOneLeavesNothing()
    {
        var lockPath = Path.Combine(_dir, "web.lock");
        using (var held = WebHostLock.TryAcquire(lockPath)!)
        {
            held.PublishInfo(Info, 5290, Args);
            held.EndedByItself("the computer was shut down");
        }
        using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Info)))
        {
            Assert.Equal("the computer was shut down", doc.RootElement.GetProperty("ended").GetString());
            Assert.Equal(Args, doc.RootElement.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
        }

        using (var held = WebHostLock.TryAcquire(lockPath)!) held.PublishInfo(Info, 5290, Args);
        Assert.False(File.Exists(Info));
    }
}
