using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// The worktrack adapter against the real <c>worktrack-mcp</c>, on a private worktrack daemon: <c>HOME</c> and
/// <c>WORKTRACK_DB</c> point into a temp folder, so it has its own database, no sync configuration and its own port, and
/// the user's tasks are never read or touched. Opt-in (<c>BEAGLE_WORKTRACK_IT=1</c>) and skipped where
/// <c>worktrack-mcp</c> is not installed or on Windows.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WorktrackIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bt-worktrack-it-" + Guid.NewGuid().ToString("N")[..10]);
    private McpStdioClient? _setup;
    private WorktrackSource? _source;
    private McpStdioClient? _rival;

    private static string? Command()
    {
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("BEAGLE_WORKTRACK_IT") != "1") return null;
        var resolved = AgentExecutableResolver.Resolve(Environment.GetEnvironmentVariable("BEAGLE_WORKTRACK_MCP") ?? "worktrack-mcp");
        return Path.IsPathRooted(resolved) && File.Exists(resolved) ? resolved : null;
    }

    private McpStdioClient Session(string command) => new(() =>
    {
        var psi = new ProcessStartInfo(command);
        psi.Environment["HOME"] = Path.Combine(_root, "home");
        psi.Environment["WORKTRACK_DB"] = Path.Combine(_root, "wt.db");
        return psi;
    }, "worktrack", TimeSpan.FromSeconds(60));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _source?.Dispose();
        _setup?.Dispose();
        _rival?.Dispose();
        // The private daemon the shim started: stop it by the pid it recorded.
        try
        {
            var daemon = Path.Combine(_root, "daemon.json");
            if (File.Exists(daemon))
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(daemon));
                using var p = Process.GetProcessById(doc.RootElement.GetProperty("pid").GetInt32());
                p.Kill(entireProcessTree: true);
                p.WaitForExit(TestTimeouts.Hang);
            }
        }
        catch (Exception) { /* already gone */ }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<JsonElement> Must(McpStdioClient c, string tool, object args)
    {
        var r = await c.CallToolAsync(tool, args, CancellationToken.None).WaitAsync(Bound);
        Assert.False(r.IsError, $"{tool}: {r.Text}");
        return r.Structured!.Value;
    }

    private async Task<string> NewTask(string title)
    {
        var t = await Must(_setup!, "task_create", new
        {
            workspace = "btit", title, content = "Probe.\nIMPACT: sync - a probe", tags = new[] { "btprobe" }, status = "todo",
        });
        return t.GetProperty("id").GetString()!;
    }

    [SkippableFact]
    public async Task TheLeaseLifecycle_AgainstRealWorktrack()
    {
        var command = Command();
        Skip.If(command is null, "set BEAGLE_WORKTRACK_IT=1 on a host with worktrack-mcp (not Windows)");
        _setup = Session(command!);
        await Must(_setup, "workspace_create", new { name = "btit" });
        // A drain-runnable template claiming a non-standard tag: what worktrack's filing checks ask before a task is filed.
        await Must(_setup, "template_apply", new
        {
            workspace = "btit", name = "probe", autoAttachOnTags = new[] { "btprobe" },
            steps = new object[]
            {
                new { kind = "agent", name = "impl", specJson = new { runner = "acp", model_category = "review", agent = new { argv = new[] { "true" } }, fs = "read_write" } },
                new { kind = "command", name = "check", specJson = new { argv = new[] { "true" } } },
            },
        });
        var first = await NewTask("bt integration: first");
        var second = await NewTask("bt integration: second");

        _source = new WorktrackSource(Session(command!), () => "https://track.example");
        var config = new BacklogSourceConfig
        {
            Id = "src_it", Kind = "worktrack", Project = "p", ProjectName = "P",
            Settings = new Dictionary<string, string> { ["workspace"] = "btit" },
        };
        const string holder = "beagleterm@it/bl_0000000001";

        var pull = await _source.PullAsync(config, CancellationToken.None).WaitAsync(Bound);
        Assert.Contains(pull.Items, i => i.Ref == first && i.Url == $"https://track.example/ui/tasks/{first}");

        var claimed = Assert.IsType<SourceClaim.Claimed>(await _source.ClaimAsync(config, first, holder, CancellationToken.None).WaitAsync(Bound));
        Assert.StartsWith(holder + "#s:", claimed.Lease.Grant);
        Assert.DoesNotContain((await _source.PullAsync(config, CancellationToken.None).WaitAsync(Bound)).Items, i => i.Ref == first);

        // Another session (another BeagleTerm, a drain) cannot take it while it is held.
        _rival = Session(command!);
        var rival = new WorktrackSource(_rival);
        Assert.IsType<SourceClaim.Taken>(await rival.ClaimAsync(config, first, "someone@else/x", CancellationToken.None).WaitAsync(Bound));

        Assert.IsType<SourceRenewal.Renewed>(await _source.RenewAsync(config, first, holder, CancellationToken.None).WaitAsync(Bound));

        // The template's workflow is unfinished, so worktrack will not close it: it goes to review, lease let go.
        var completed = await _source.CompleteAsync(config, first, holder, CancellationToken.None).WaitAsync(Bound);
        Assert.StartsWith("review:", completed);
        var after = await Must(_setup, "task_get", new { id = first });
        Assert.Equal("review", after.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("leaseHolder").ValueKind);

        Assert.IsType<SourceClaim.Claimed>(await _source.ClaimAsync(config, second, holder, CancellationToken.None).WaitAsync(Bound));
        Assert.Equal("released, back to todo",
            await _source.ReleaseAsync(config, second, holder, "the agent exited with 1", CancellationToken.None).WaitAsync(Bound));
        var released = await Must(_setup, "task_get", new { id = second });
        Assert.Equal("todo", released.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, released.GetProperty("leaseHolder").ValueKind);
    }
}
