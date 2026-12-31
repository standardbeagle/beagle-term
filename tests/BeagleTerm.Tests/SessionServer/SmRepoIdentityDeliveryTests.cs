using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Integration;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// B1 end to end through a real daemon: <c>repo</c> + <c>repoSeq</c> on the <c>sm.connect</c>
/// reply and on every <c>sm.complete</c>, following the session's cwd, with the sequence rising
/// by one per completion.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class SmRepoIdentityDeliveryTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private readonly TestTempDir _temp = TestTempDir.Create("repodel");
    private string _root => _temp.File("root");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _temp.Dispose();
    }

    [Fact]
    public async Task Connect_and_each_completion_carry_the_identity_of_the_cwd_with_a_rising_sequence()
    {
        var repo = Path.Combine(_root, "proj");
        var gitDir = Path.Combine(repo, ".git");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/trunk\n");
        File.WriteAllText(Path.Combine(gitDir, "config"),
            "[remote \"origin\"]\n\turl = git@github.com:Acme/Proj.git\n");
        var outside = Path.Combine(_root, "plain");
        Directory.CreateDirectory(outside);

        var connected = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", sessionKey = "repo-id-" + Guid.NewGuid().ToString("N"), requestedCwd = repo });
        Assert.False(connected.IsError, connected.Error?.Message);
        var reply = connected.Result!.Value;
        var smId = reply.GetProperty("sessionManagerId").GetString()!;
        Assert.Equal("repo", reply.GetProperty("repo").GetProperty("state").GetString());
        Assert.Equal("trunk", reply.GetProperty("repo").GetProperty("branch").GetString());
        Assert.Equal("github.com/Acme/Proj", reply.GetProperty("repo").GetProperty("originUrl").GetString());
        var connectSeq = reply.GetProperty("repoSeq").GetInt64();

        var completes = new ConcurrentDictionary<string, TaskCompletionSource<JsonElement>>();
        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method != "sm.complete" || e.Params is not { } p) return;
            var id = p.GetProperty("executionId").GetString()!;
            completes.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(p.Clone());
        }

        async Task<JsonElement> Exec(string command)
        {
            var resp = await _bridge.SendRequestAsync("sm.exec", new { command, sessionId = smId, bashMode = false });
            Assert.False(resp.IsError, resp.Error?.Message);
            var execId = resp.Result!.Value.GetProperty("executionId").GetString()!;
            return await completes.GetOrAdd(execId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously))
                .Task.WaitAsync(TestTimeouts.Hang);
        }

        _bridge.NotificationReceived += OnNotification;
        try
        {
            var first = await Exec("Write-Output 'in repo'");
            Assert.Equal("repo", first.GetProperty("repo").GetProperty("state").GetString());
            Assert.Equal("trunk", first.GetProperty("repo").GetProperty("branch").GetString());
            Assert.Equal(connectSeq + 1, first.GetProperty("repoSeq").GetInt64());

            var second = await Exec($"Set-Location -LiteralPath '{outside.Replace("'", "''")}'");
            Assert.Equal(outside, second.GetProperty("cwd").GetString());
            Assert.Equal(connectSeq + 2, second.GetProperty("repoSeq").GetInt64());
            // The temp directory is not inside a checkout on any machine this runs on; if it ever
            // is, the identity must at least not be the project's.
            var state = second.GetProperty("repo").GetProperty("state").GetString();
            if (state == "repo")
                Assert.NotEqual(first.GetProperty("repo").GetProperty("root").GetString(),
                    second.GetProperty("repo").GetProperty("root").GetString());
            else
                Assert.Equal("none", state);

            // The folder became a repository after it was looked at, as when `git init` makes it in a terminal of its
            // own: a folder change into it reads it again, not the "none" kept from that look.
            await Exec($"Set-Location -LiteralPath '{repo.Replace("'", "''")}'");
            Directory.CreateDirectory(Path.Combine(outside, ".git"));
            File.WriteAllText(Path.Combine(outside, ".git", "HEAD"), "ref: refs/heads/fresh\n");
            var entered = await Exec($"Set-Location -LiteralPath '{outside.Replace("'", "''")}'");
            Assert.Equal("repo", entered.GetProperty("repo").GetProperty("state").GetString());
            Assert.Equal("fresh", entered.GetProperty("repo").GetProperty("branch").GetString());
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }
}
