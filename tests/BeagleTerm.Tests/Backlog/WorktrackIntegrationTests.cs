using System.Text.Json;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// The worktrack adapter against a real worktrack, through this host's own <c>worktrack mcp</c> and login. Opt-in:
/// <c>BEAGLE_WORKTRACK_IT</c> names a workspace made for tests (one no worker drains), and the test skips without it. It
/// creates its own two tasks and closes or cancels them; it takes no other.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WorktrackIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private static readonly string? Workspace = Environment.GetEnvironmentVariable("BEAGLE_WORKTRACK_IT");
    private readonly List<string> _made = [];
    private McpStdioClient? _setup;
    private WorktrackSource? _source;
    private WorktrackSource? _rival;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _source?.Dispose();
        _rival?.Dispose();
        try
        {
            foreach (var id in _made)
            {
                var task = await Read(id);
                if (task.GetProperty("status").GetString() is "done" or "cancelled") continue;
                await Must("task_update", new { id, expectedVersion = task.GetProperty("version").GetInt64(), patch = new { status = "cancelled" } });
            }
        }
        finally { _setup?.Dispose(); }
    }

    private async Task<JsonElement> Must(string tool, object args)
    {
        var r = await _setup!.CallToolAsync(tool, args, CancellationToken.None).WaitAsync(Bound);
        Assert.False(r.IsError, $"{tool}: {r.Text}");
        return r.Body!.Value;
    }

    private async Task<JsonElement> Read(string id) => (await Must("task_get", new { id })).GetProperty("task");

    private async Task<string> NewTask(string title)
    {
        var made = await Must("task_create", new { workspace = Workspace, title, body = "A probe by BeagleTerm's tests.", status = "todo", priority = "none" });
        var id = made.GetProperty("id").GetString()!;
        _made.Add(id);
        return id;
    }

    [SkippableFact]
    public async Task TheLeaseLifecycle_AgainstRealWorktrack()
    {
        Skip.If(string.IsNullOrEmpty(Workspace), "set BEAGLE_WORKTRACK_IT to a worktrack workspace made for tests");
        _setup = new McpStdioClient(WorktrackSource.StartInfo, "worktrack");
        var first = await NewTask("BeagleTerm integration: first");
        var second = await NewTask("BeagleTerm integration: second");
        _source = new WorktrackSource(defaultWebBase: () => "https://track.example");
        var config = new BacklogSourceConfig
        {
            Id = "src_it", Kind = "worktrack", Project = "p", ProjectName = "P",
            Settings = new Dictionary<string, string> { ["workspace"] = Workspace! },
        };
        const string holder = "beagleterm@it/bl_0000000001";

        var pull = await _source.PullAsync(config, CancellationToken.None).WaitAsync(Bound);
        Assert.Contains(pull.Items, i => i.Ref == second && i.Url == $"https://track.example/ui/t/{second}");

        // The second one, though the first is older: a claim takes the chosen task.
        var claim = Assert.IsType<SourceClaim.Claimed>(await _source.ClaimAsync(config, second, holder, null, CancellationToken.None).WaitAsync(Bound));
        var lease = new BacklogLease(holder, null, claim.Lease.ExpiresAt, 30, DateTime.UtcNow, null, BacklogLease.Held);
        Assert.Equal("doing", (await Read(second)).GetProperty("status").GetString());
        Assert.Equal("todo", (await Read(first)).GetProperty("status").GetString());

        _rival = new WorktrackSource();
        Assert.IsType<SourceClaim.Taken>(await _rival.ClaimAsync(config, second, "someone@else/x", null, CancellationToken.None).WaitAsync(Bound));
        Assert.IsType<SourceRenewal.Renewed>(await _source.RenewAsync(config, second, lease, CancellationToken.None).WaitAsync(Bound));
        Assert.Equal("released, back to todo",
            await _source.ReleaseAsync(config, second, lease, "the agent exited with 1", CancellationToken.None).WaitAsync(Bound));
        Assert.Equal("todo", (await Read(second)).GetProperty("status").GetString());
        Assert.IsType<SourceClaim.Claimed>(await _rival.ClaimAsync(config, second, "someone@else/x", null, CancellationToken.None).WaitAsync(Bound));

        // A task without a workflow, as most are, is closed when its run succeeds.
        Assert.IsType<SourceClaim.Claimed>(await _source.ClaimAsync(config, first, holder, null, CancellationToken.None).WaitAsync(Bound));
        Assert.Equal("done", await _source.CompleteAsync(config, first, lease, CancellationToken.None).WaitAsync(Bound));
        Assert.Equal("done", (await Read(first)).GetProperty("status").GetString());
    }
}
