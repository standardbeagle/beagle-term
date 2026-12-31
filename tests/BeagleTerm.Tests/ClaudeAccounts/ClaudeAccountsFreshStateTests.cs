using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.ActivityPush;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ClaudeAccounts;

/// <summary>
/// The daemon keeps one list of processes for up to a second. A window that asks for the accounts afresh (the settings page
/// does as it opens) must still see a Claude that started within that second: it was told that no session runs on the
/// account, so the card for a full account stayed away until the next read, minutes later.
/// </summary>
[Collection(ProcessTableSeamCollection.Name)]
public sealed class ClaudeAccountsFreshStateTests : IDisposable
{
    private readonly TestTempDir _home = TestTempDir.Create("claude-fresh");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UnixEpoch.AddDays(1));
    private readonly ClaudeAccountsRpcHandler _handler;
    private IReadOnlyList<AgentProcessDetector.ProcInfo> _table = [];
    private int _walks;

    public ClaudeAccountsFreshStateTests()
    {
        AgentProcessDetector.SnapshotSource = () => { _walks++; return _table; };
        AgentProcessDetector.SharedClock = _time;
        _handler = new ClaudeAccountsRpcHandler(new NoClaude(), _time)
        {
            Home = _home, ConfigDirOf = _ => Main, Terminals = () => [new ClaudeTerminal("t1", "api", 10, () => true)],
        };
    }

    public void Dispose()
    {
        AgentProcessDetector.SnapshotSource = null;
        AgentProcessDetector.SharedClock = TimeProvider.System;
        _handler.Dispose();
        _home.Dispose();
    }

    private string Main => Path.Combine(_home, ".claude");

    private async Task<int> SessionsAsync(bool fresh) =>
        (await _handler.StateAsync(fresh, CancellationToken.None).WaitAsync(TestTimeouts.Hang)).Folders.Sum(f => f.Sessions.Count);

    [Fact]
    public async Task AFreshRead_SeesAClaudeThatStartedAfterTheLastLook()
    {
        Assert.Equal(0, await SessionsAsync(fresh: true));
        _table = [new AgentProcessDetector.ProcInfo(10, 1, "claude", ["claude"])];
        _time.Advance(TimeSpan.FromMilliseconds(300));

        Assert.Equal(1, await SessionsAsync(fresh: true));
    }

    [Fact]
    public async Task AnyOtherRead_SharesTheDaemonsList()
    {
        AgentProcessDetector.SharedSnapshot();
        var before = _walks;
        _time.Advance(TimeSpan.FromMilliseconds(300));
        await SessionsAsync(fresh: false);

        Assert.Equal(before, _walks);
    }

    private sealed class NoClaude : IClaudeCli
    {
        public bool Installed => true;
        public Task<ClaudeWho> WhoAsync(ClaudeFolder folder, CancellationToken ct) => Task.FromResult(new ClaudeWho("a@example.com", true));
        public Task<string?> UsageAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public IClaudeLoginProcess StartLogin(ClaudeFolder folder, string? email) => throw new NotSupportedException();
    }
}
