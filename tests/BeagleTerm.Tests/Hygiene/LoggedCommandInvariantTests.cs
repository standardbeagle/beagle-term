using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// No log call is given a command, its arguments or a message payload as it is: they can hold a token, a password or
/// what the user typed, and logs are kept for days. <c>CommandLog</c> names a command for a log (its program and how many
/// arguments), <c>PayloadLog</c> a payload (its shape). A length or a count is fine.
/// <para>
/// This goes by the names such values have here, in every log call of <c>src/**/*.cs</c>. A value under another name, or one
/// put into a string before the call, is not seen: that is what the helpers' callers are read for. Nor are an exception's
/// message (<c>IQuotesCommand</c>, <c>CommandLog.StartFault</c>) and what an event carries (<c>EventLog</c> shortens it on disk).
/// </para>
/// </summary>
public class LoggedCommandInvariantTests
{
    private static readonly Regex LogCall = new(
        @"(?<![\w.])(?:[\w.]*\b(?:ServerLog|DiagnosticLog)\.(?:Log|FlushNow)|(?:CoreLog|BeagleTrace)\.(?:Note|Emit)|Console\.(?:Error\.)?Write(?:Line)?" +
        @"|_?[lL]og(?:ger)?(?:\??\.(?:Invoke|Write))?|(?:Debug|Trace)\.WriteLine|\w*Log\??\.Invoke)\(", RegexOptions.Compiled);

    private static readonly Regex Helper = new(
        @"\b(?:CommandLog|PayloadLog)\.\w+\((?>[^()]|(?<open>\()|(?<-open>\)))*(?(open)(?!))\)", RegexOptions.Compiled);

    private static readonly Regex Size = new(@"[\w.!?]+\.(?:Length|Count)\b", RegexOptions.Compiled);
    private static readonly Regex FieldName = new(@"\b\w+\s*=(?![=>])", RegexOptions.Compiled);
    private static readonly Regex Hole = new(@"\{([^{}]+)\}", RegexOptions.Compiled);
    private static readonly Regex Literal = new(@"\$?@?""(?:\\.|[^""\\])*""", RegexOptions.Compiled);

    private static readonly Regex Command = new(
        @"\b(?:command|commandLine|cmd|args|argv|arguments|payload|launchLine|evidence(?!\.(?:Source|Turn)\b))\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary><c>&lt;relpath&gt;::&lt;the call's arguments&gt;</c> → why it says nothing of a command line.</summary>
    private static readonly Dictionary<string, string> Fine = new(StringComparer.Ordinal)
    {
        ["src/BeagleTerm/App/AppHost.cs::$\"[AppHost] {command} requested\""] = "an AppCommand: Exit or CloseAll",
        ["src/BeagleTerm.SessionServer/SmartCd/ZoxideClient.cs::$\"smart cd: zoxide {args[0]} gave no answer in {RunTimeout.TotalSeconds:0}s; skipped\""] =
            "our own subcommand (add, query)",
        ["src/BeagleTerm.SessionServer/Program.cs::$\"--hash-dir: not a directory: {args[1]}\""] = "answers the person who typed it, on their terminal",
        ["src/BeagleTerm.SessionServer/LiveUpgrade/HandoverManifest.cs::$\"shellResume: more than {MaxWaiting} conversations wait for one shell: {gone.Agent} {Shutdown.ShellAgentResume.ConversationId(gone.Argv) ?? \"-\"} is not kept\""] =
            "the conversation's id, which is only ever a UUID (ClaudeTurnTail.FromArgv), and nothing else of the line",
        ["src/BeagleTerm.Web/Program.cs::$\"beagle-web: unknown or incomplete argument {args[i]}\""] = "answers the person who typed it, on their terminal",
        ["src/BeagleTerm/App/Handlers/RemoteAccessMessageHandler.cs::$\"[RemoteAccess] revoked {deviceId} on a web host on {Str(payload, \"connectionKey\")}\""] =
            "one id of the payload",
        ["src/BeagleTerm/App/Handlers/RemoteAccessMessageHandler.cs::$\"[RemoteAccess] {scope} {(enabled.Value ? \"on\" : \"off\")} for {deviceId} on a web host on {Str(payload, \"connectionKey\")}\""] =
            "one id of the payload",
    };

    [Fact]
    public void NoLogCall_IsGivenACommandLineOrAPayload()
    {
        var root = RepoRoot();
        var found = new HashSet<string>(StringComparer.Ordinal);
        var calls = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal)) continue;
            foreach (var (text, bad) in Calls(File.ReadAllText(file)))
            {
                calls++;
                if (bad) found.Add($"{rel}::{text}");
            }
        }

        Assert.True(calls > 500, $"only {calls} log calls found: the scan no longer sees them");
        var unknown = found.Except(Fine.Keys).Order().ToList();
        Assert.True(unknown.Count == 0,
            "These log calls are given a command, its arguments or a payload. Use CommandLog.Name / CommandLog.Program or PayloadLog.Shape:\n" + string.Join("\n", unknown));
        var gone = Fine.Keys.Except(found).ToList();
        Assert.True(gone.Count == 0, "Listed as fine, but no longer in the source; delete them:\n" + string.Join("\n", gone));
    }

    [Theory]
    [InlineData("ServerLog.Log($\"spawn: {command}\");", true)]
    [InlineData("ServerLog.Log($\"spawn: [{string.Join(' ', args)}]\");", true)]
    [InlineData("ServerLog.Log(\"spawn: \" + commandLine);", true)]
    [InlineData("_log?.Invoke($\"ran {process.Command}\");", true)]
    [InlineData("DiagnosticLog.Log($\"got {JsonSerializer.Serialize(payload)}\");", true)]
    [InlineData("ServerLog.Log($\"{CommandLog.Name(command, args)} next to {command}\");", true)]
    [InlineData("ServerLog.Log($\"spawn: {CommandLog.Name(command, args.Skip(1).ToArray())}\");", false)]
    [InlineData("ServerLog.Log($\"sending {command.Length} chars, {args?.Count} args\");", false)]
    [InlineData("ServerLog.Log(\"the command's payload\");", false)]
    [InlineData("BeagleTrace.Emit(Pty, \"create\", new { command = CommandLog.Name(command) });", false)]
    [InlineData("BeagleTrace.Emit(Pty, \"create\", new { command = options.Command });", true)]
    [InlineData("ServerLog.Log($\"reported {state}: {evidence}\");", true)]
    [InlineData("ServerLog.Log($\"armed ({evidence.Source}, turn={evidence.Turn})\");", false)]
    [InlineData("// ServerLog.Log($\"spawn: {command}\");", false)]
    public void TheScan_TellsThemApart(string line, bool bad) => Assert.Equal(bad, Calls(line).Any(c => c.Bad));

    private static IEnumerable<(string Text, bool Bad)> Calls(string source)
    {
        var code = SourceStrippers.CSharp(source).Code;
        foreach (Match call in LogCall.Matches(code))
        {
            var line = code.LastIndexOf('\n', call.Index) + 1;
            if (Regex.IsMatch(code[line..call.Index], @"\b(?:void|static|Task)\s+$")) continue; // a declaration
            var text = Regex.Replace(Arguments(code, call.Index + call.Length), @"\s+", " ").Trim();
            var rest = Size.Replace(Helper.Replace(text, "_"), "0");
            var values = new StringBuilder(Literal.Replace(rest, ""));
            foreach (Match hole in Hole.Matches(rest)) values.Append(' ').Append(Literal.Replace(hole.Groups[1].Value, ""));
            yield return (text, Command.IsMatch(FieldName.Replace(values.ToString(), "")));
        }
    }

    private static string Arguments(string code, int start)
    {
        var depth = 1;
        var end = start;
        while (end < code.Length && depth > 0)
        {
            if (code[end] == '(') depth++;
            else if (code[end] == ')') depth--;
            end++;
        }
        return code[start..Math.Max(start, end - 1)];
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) return dir.FullName;
        throw new InvalidOperationException("BeagleTerm.sln not found above the test output");
    }
}
