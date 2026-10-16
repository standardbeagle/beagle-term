using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// No message handler may block a thread on a task. A handler's synchronous prefix runs on the
/// GUI's WebSocket read thread, and a handler that parks a pool thread on a bridge does it for as
/// long as the bridge takes — a whole reconnect. Both were real: during a reconnect the read loop
/// stopped reading and every heartbeat with it, and the first command after it failed with
/// "pty:resolveCommand: no reply and no progress". The bridge calls handlers reach are async now;
/// this keeps a blocking wait from coming back into any handler, and keeps handlers off the few
/// sync-over-async <c>ISessionContext</c> members that remain for other callers.
/// </summary>
public class HandlerBlockingInvariantTests
{
    // `.Result` is only a block when its receiver is a task: a JSON-RPC response's or an outcome's
    // Result property is not. So it is matched on a task-named receiver (`task.Result`,
    // `tcs.Task.Result`, `pendingTask.Result`) or straight off a call (`FooAsync().Result`).
    private static readonly Regex Blocking = new(
        @"\.GetAwaiter\(\)\s*\.GetResult\(\)|\.Wait\(|\bTask\.WaitAll\(|\bTask\.WaitAny\(" +
        @"|\b\w*[Tt]ask\w*\.Result\b|Async\([^;]*?\)\.Result\b",
        RegexOptions.Compiled);

    /// <summary>
    /// Core code a message handler reaches synchronously, scanned with the handlers: the ACP
    /// channels (<c>IAcpChannel</c> implementations) and the service the local one wraps. The
    /// in-process fallback's close ran <c>AcpService.CloseSession</c> — sync-over-async, up to 5s
    /// plus a kill — on the GUI's read thread, invisible to a scan of the handler files alone.
    /// </summary>
    private static readonly string[] HandlerReachableDirectories =
    [
        Path.Combine("src", "BeagleTerm.Core", "Acp"),
        Path.Combine("src", "BeagleTerm", "Acp"),
    ];

    /// <summary>
    /// Files in those directories that may block, each with why. Entries are debt, not exemptions
    /// to grow: an entry that no longer blocks fails <see cref="Exemptions_StillBlock"/>.
    /// </summary>
    private static readonly Dictionary<string, string> Exemptions = new()
    {
        // The shell PATH probe waits on a child process it started, bounded (ProbeTimeout plus
        // PipeDrainTimeout), and only off Windows: on the GUI's platform Resolve reads the
        // registry instead and never reaches it. On a daemon it runs inside an agent spawn.
        ["src/BeagleTerm.Core/Acp/AgentExecutableResolver.cs"] =
            "debt: bounded child-process probe, Unix-only (the daemon side of an agent spawn)",
    };

    [Theory]
    [InlineData("var x = task.Result;", true)]
    [InlineData("return tcs.Task.Result;", true)]
    [InlineData("var v = pendingTask.Result.Value;", true)]
    [InlineData("var r = RunAsync(a, b).Result;", true)]
    [InlineData("if (response.Result is { } result)", false)]
    [InlineData("[\"result\"] = outcome.Result,", false)]
    [InlineData("if (outcome.Result is not { } sample) return null;", false)]
    public void TheBlockingPattern_CatchesABareTaskResult_AndNotAResponsesResult(string line, bool blocks)
        => Assert.Equal(blocks, Blocking.IsMatch(line));

    [Fact]
    public void HandlerReachableCoreCode_NeverBlocksAThreadOnATask()
    {
        var root = FindRepoRoot();
        var violations = new List<string>();
        foreach (var file in HandlerReachableFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (Exemptions.ContainsKey(relative)) continue;
            var lines = StripComments(File.ReadAllText(file)).Split('\n');
            for (var i = 0; i < lines.Length; i++)
                if (Blocking.IsMatch(lines[i]))
                    violations.Add($"{relative}:{i + 1}: {lines[i].Trim()}");
        }

        Assert.True(violations.Count == 0,
            "Code a message handler reaches blocks a thread on a task. Make the path async end to " +
            "end; see HandlerBlockingInvariantTests:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Exemptions_StillBlock()
    {
        var root = FindRepoRoot();
        foreach (var relative in Exemptions.Keys)
        {
            var path = Path.Combine(root, relative);
            Assert.True(File.Exists(path), $"exempted file {relative} no longer exists; drop its entry");
            Assert.True(StripComments(File.ReadAllText(path)).Split('\n').Any(Blocking.IsMatch),
                $"{relative} no longer blocks; drop its exemption");
        }
    }

    private static List<string> HandlerReachableFiles(string root)
    {
        var files = HandlerReachableDirectories
            .SelectMany(dir => Directory.EnumerateFiles(Path.Combine(root, dir), "*.cs", SearchOption.AllDirectories))
            .ToList();
        Assert.Contains(files, f => f.EndsWith("LocalAcpChannel.cs", StringComparison.Ordinal));
        Assert.Contains(files, f => f.EndsWith("RemoteAcpChannel.cs", StringComparison.Ordinal));
        return files;
    }

    // ISessionContext members still implemented as sync-over-async (no handler uses them today).
    private static readonly Regex SyncContextCall = new(
        @"\.(GetChildren|ResolveEditor|GetCompletions)\(",
        RegexOptions.Compiled);

    [Fact]
    public void MessageHandlers_NeverBlockAThreadOnATask()
    {
        var root = FindRepoRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "src", "BeagleTerm", "App", "Handlers"), "*.cs", SearchOption.AllDirectories)
            .Append(Path.Combine(root, "src", "BeagleTerm", "App", "MessageDispatcher.cs"))
            .ToList();
        Assert.True(files.Count > 10, "the handler directory was not found");

        var violations = new List<string>();
        foreach (var file in files)
        {
            var lines = StripComments(File.ReadAllText(file)).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (Blocking.IsMatch(lines[i]) || SyncContextCall.IsMatch(lines[i]))
                    violations.Add($"{Path.GetRelativePath(root, file).Replace('\\', '/')}:{i + 1}: {lines[i].Trim()}");
            }
        }

        Assert.True(violations.Count == 0,
            "A message handler blocks a thread on a task (or calls a sync-over-async ISessionContext " +
            "member). Await an async API instead; see HandlerBlockingInvariantTests:\n" + string.Join("\n", violations));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    /// <summary>Removes // and /* */ comments, keeping newlines so line numbers stay right.</summary>
    private static string StripComments(string code)
    {
        var sb = new StringBuilder(code.Length);
        var i = 0;
        while (i < code.Length)
        {
            if (code[i] == '"')
            {
                var start = i++;
                while (i < code.Length && code[i] != '"' && code[i] != '\n') { if (code[i] == '\\') i++; i++; }
                i = Math.Min(i + 1, code.Length);
                sb.Append(code, start, i - start);
                continue;
            }
            if (code[i] == '/' && i + 1 < code.Length && code[i + 1] == '/')
            {
                while (i < code.Length && code[i] != '\n') i++;
                continue;
            }
            if (code[i] == '/' && i + 1 < code.Length && code[i + 1] == '*')
            {
                var end = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                var stop = end < 0 ? code.Length : end + 2;
                for (var k = i; k < stop; k++) if (code[k] == '\n') sb.Append('\n');
                i = stop;
                continue;
            }
            sb.Append(code[i++]);
        }
        return sb.ToString();
    }
}
