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
    private static readonly Regex Blocking = new(
        @"\.GetAwaiter\(\)\s*\.GetResult\(\)|\.Wait\(|\bTask\.WaitAll\(|\bTask\.WaitAny\(",
        RegexOptions.Compiled);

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
