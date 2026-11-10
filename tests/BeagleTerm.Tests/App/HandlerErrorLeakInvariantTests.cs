using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Enforces AGENTS.md security requirement 3 at the source level: no GUI handler puts a caught
/// exception's <c>Message</c> on the wire. Every <c>Reply</c>/<c>ReplyAs</c>/<c>ReplyError</c>/
/// <c>ReplyErrorAs</c>/<c>SendError</c>/<c>Send</c> argument list under <c>src/BeagleTerm/App</c>
/// is scanned for <c>ex.Message</c> (any exception variable — <c>ex</c>, <c>e</c>, <c>*Ex</c>,
/// <c>*Exception</c>); a hit fails the gate with file:line.
///
/// <para>
/// The dispatcher's catch-all was fixed once (<c>ErrorSanitizer.ForClient</c>) and the handlers'
/// own catch blocks were not, so eleven of them kept forwarding paths, host names and inner RPC
/// text verbatim. Same shape as <c>CapabilityBoundaryInvariantTests</c>: a lint that reads the
/// source, because a runtime test can only cover the failure it thought to provoke.
/// </para>
///
/// <para>
/// The sink set is deliberately wider than <c>_sender.*</c>, because the first version of this
/// lint proved less than its name claimed. It also covers a bare <c>_send(...)</c> delegate (the
/// shape <c>PortForwardService</c> and <c>PtyEventCoordinator</c> are given instead of a
/// <c>MessageSender</c>), <c>WriteErrorResponseAsync(...)</c> (<c>ViewFileServer</c>'s HTTP
/// surface, which reaches the same browser), and any <c>error =</c> / <c>Error =</c> field
/// assignment — a payload object is often built into a local before it is sent, and the send call
/// then carries nothing but the variable name.
/// </para>
///
/// <para>
/// Scanned roots: <c>src/BeagleTerm/App</c>, <c>src/BeagleTerm/Pty/Transport</c> and
/// <c>src/BeagleTerm/PowerShell</c> (the bridge contexts whose results handlers forward). The transport
/// owns a <c>MessageSender</c> (<c>CredentialPromptService</c>) and composes the
/// <c>ConnectionFailedException</c> text that <c>ErrorSanitizer</c> allowlists as user-composed, so
/// it is on the same side of the boundary as a handler.
/// </para>
///
/// <para>
/// What this CANNOT see: a leak that reaches the wire through a field not spelled
/// <c>.Message</c> — <c>connection:stateChanged</c> forwards <c>e.Error</c>, a string the
/// transport filled in from an exception one call earlier. Data flow is out of scope for a
/// regex; the fix belongs at the producer. Do not read a green run here as proof that no
/// unscrubbed text reaches the frontend.
/// </para>
///
/// <para>
/// <c>response.Error?.Message</c> is deliberately NOT flagged: that is a daemon RPC error, already
/// allowlisted by <c>RpcErrorScrub</c> on the other side of the bridge. Progress and result
/// messages (<c>p.Message</c>, <c>r.Message</c>) are data, not exceptions.
/// </para>
/// </summary>
public class HandlerErrorLeakInvariantTests
{
    // Calls whose argument lists reach the frontend: a MessageSender method, the bare `_send`
    // delegate handed to services that have no sender, and ViewFileServer's HTTP error writer.
    private static readonly Regex WireCall = new(
        @"(?:\.(Send|SendError|Reply|ReplyAs|ReplyError|ReplyErrorAs)|\b(_send|WriteErrorResponseAsync))\s*\(",
        RegexOptions.Compiled);

    // An `error = …` / `Error = …` field, wherever it is written: a payload object is often built
    // into a local and only then sent, so the send call itself carries nothing to scan. `\b`
    // before `[Ee]` keeps `RedirectStandardError =` out. `==` is excluded by the negated class.
    private static readonly Regex ErrorField = new(
        @"\b([Ee]rror)\s*=\s*[^=]",
        RegexOptions.Compiled);

    // An exception variable's Message. Matches `ex.Message`, `e.Message`, `innerEx.Message`,
    // `exception.Message`; does not match `response.Error?.Message` (the `?` breaks the
    // identifier) or `p.Message` / `r.Message` / `result.Message`.
    private static readonly Regex ExceptionMessage = new(
        @"\b(ex|e|[A-Za-z_]\w*(Ex|Exception|exception))\.Message\b",
        RegexOptions.Compiled);

    private static readonly string[] ScannedSourceDirs =
    [
        Path.Combine("src", "BeagleTerm", "App"),
        Path.Combine("src", "BeagleTerm", "Pty", "Transport"),
        Path.Combine("src", "BeagleTerm", "PowerShell"),
    ];

    [Fact]
    public void GuiHandlers_NeverPutACaughtExceptionMessageOnTheWire()
    {
        var repoRoot = FindRepoRoot();

        var violations = new List<string>();
        foreach (var relDir in ScannedSourceDirs)
        {
            var dir = Path.Combine(repoRoot, relDir);
            Assert.True(Directory.Exists(dir), $"Scanned source directory not found: {relDir}");

            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var code = StripComments(File.ReadAllText(file));
                var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                foreach (var (offset, sink) in Sinks(code))
                {
                    var hit = ExceptionMessage.Match(code, offset.Start, offset.Length);
                    if (!hit.Success) continue;

                    var line = 1 + code.AsSpan(0, hit.Index).Count('\n');
                    var violation = $"{rel}:{line}: {sink} ... {hit.Value} ...";
                    // A leak inside `error = …` inside a `Send(…)` is one defect, two sinks.
                    if (!violations.Contains(violation)) violations.Add(violation);
                }
            }
        }

        Assert.True(violations.Count == 0,
            "A handler reply must never carry a caught exception's Message (AGENTS.md security " +
            "requirement 3). Route it through ErrorSanitizer.ForClient(ex) — extend its " +
            "type allowlist if the message is genuinely user-facing — and log the exception with " +
            "DiagnosticLog. Offending call sites:\n" + string.Join("\n", violations));
    }

    [Theory]
    [InlineData("_sender.ReplyError(\"x\", ids, ex.Message);", true)]
    [InlineData("_sender.ReplyError(\"x\", ids, $\"Failed: {ex.Message}\");", true)]
    [InlineData("_sender.Send(\"x:error\", new {\n    id,\n    error = ex.Message\n});", true)]
    [InlineData("_sender.SendError($\"Failed: {innerEx.Message}\");", true)]
    [InlineData("_sender.ReplyError(\"x\", ids, ErrorSanitizer.ForClient(ex));", false)]
    [InlineData("_sender.Send(\"sm:error\", new { error = response.Error?.Message ?? \"failed\" });", false)]
    [InlineData("_sender.Send(\"sm:connecting\", new { stage = p.Stage, message = p.Message });", false)]
    [InlineData("DiagnosticLog.Log($\"failed: {ex.Message}\"); _sender.Send(\"x\", new { ok = true });", false)]
    [InlineData("// _sender.Send(\"x\", new { error = ex.Message });", false)]
    // The sinks the first version of this lint could not see.
    [InlineData("_send(\"forward:error\", new { remotePort, error = ex.Message });", true)]
    [InlineData("await WriteErrorResponseAsync(context, 500, ex.Message);", true)]
    [InlineData("var payload = new { error = ex.Message };\n_sender.Send(\"x\", payload);", true)]
    [InlineData("Error = $\"Deploy failed: {deployEx.Message}\",", true)]
    [InlineData("_send(\"forward:error\", new { error = ErrorSanitizer.ForClient(ex) });", false)]
    [InlineData("var payload = new { error = scrubbed };\n_sender.Send(\"x\", payload);", false)]
    // Not an error field: the property name only ends in "Error".
    [InlineData("var psi = new ProcessStartInfo { RedirectStandardError = true };\nLog(ex.Message);", false)]
    // A comparison, not an assignment.
    [InlineData("if (response.Error == null) Log(ex.Message);", false)]
    public void Scanner_FlagsExactlyTheLeakingShapes(string snippet, bool expectViolation)
    {
        var code = StripComments(snippet);
        var found = Sinks(code)
            .Any(s => ExceptionMessage.Match(code, s.Range.Start, s.Range.Length).Success);
        Assert.Equal(expectViolation, found);
    }

    /// <summary>
    /// Every region of <paramref name="code"/> whose text can reach a client: the argument list of
    /// a wire call, and the right-hand side of an <c>error =</c> / <c>Error =</c> assignment.
    /// Returned as offsets into the same string so reported line numbers stay right.
    /// </summary>
    private static IEnumerable<((int Start, int Length) Range, string Sink)> Sinks(string code)
    {
        foreach (Match call in WireCall.Matches(code))
        {
            var argsStart = call.Index + call.Length;
            var argsEnd = FindClosingParen(code, argsStart);
            if (argsEnd < 0) continue;
            var name = call.Groups[1].Success ? "." + call.Groups[1].Value : call.Groups[2].Value;
            yield return ((argsStart, argsEnd - argsStart), $"{name}(");
        }

        foreach (Match field in ErrorField.Matches(code))
        {
            // The match ends one char INTO the right-hand side (the `[^=]`), so back up one.
            var rhsStart = field.Index + field.Length - 1;
            var rhsEnd = FindExpressionEnd(code, rhsStart);
            yield return ((rhsStart, rhsEnd - rhsStart), $"{field.Groups[1].Value} =");
        }
    }

    /// <summary>
    /// End of the expression starting at <paramref name="start"/>: the first <c>,</c> <c>;</c>
    /// <c>)</c> <c>}</c> or <c>]</c> that is not nested inside brackets or a string literal. That
    /// is where an object-initializer field or a statement's value stops.
    /// </summary>
    private static int FindExpressionEnd(string code, int start)
    {
        var depth = 0;
        var i = start;
        while (i < code.Length)
        {
            var c = code[i];
            if (c == '"') { i = SkipString(code, i); continue; }
            if (c is '(' or '{' or '[') depth++;
            else if (c is ')' or '}' or ']')
            {
                if (depth == 0) return i;
                depth--;
            }
            else if ((c == ',' || c == ';') && depth == 0) return i;
            i++;
        }
        return code.Length;
    }

    /// <summary>
    /// Index of the parenthesis closing the argument list that starts at <paramref name="start"/>,
    /// skipping string literals (an interpolated one may contain parentheses and braces).
    /// Returns -1 if the file ends first.
    /// </summary>
    private static int FindClosingParen(string code, int start)
    {
        var depth = 1;
        var i = start;
        while (i < code.Length)
        {
            var c = code[i];
            if (c == '"')
            {
                i = SkipString(code, i);
                continue;
            }
            if (c == '\'' && i + 2 < code.Length)
            {
                // char literal: 'x' or '\n'
                i = code[i + 1] == '\\' ? i + 4 : i + 3;
                continue;
            }
            if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return i;
            i++;
        }
        return -1;
    }

    /// <summary>Returns the index just past a string literal starting at <paramref name="quote"/>.</summary>
    private static int SkipString(string code, int quote)
    {
        // Raw string literal ("""...""") — used for JSON in handlers.
        if (quote + 2 < code.Length && code[quote + 1] == '"' && code[quote + 2] == '"')
        {
            var end = code.IndexOf("\"\"\"", quote + 3, StringComparison.Ordinal);
            return end < 0 ? code.Length : end + 3;
        }
        var verbatim = quote > 0 && code[quote - 1] == '@'
                       || quote > 1 && code[quote - 1] == '$' && code[quote - 2] == '@'
                       || quote > 1 && code[quote - 2] == '$' && code[quote - 1] == '@';
        var i = quote + 1;
        while (i < code.Length)
        {
            if (!verbatim && code[i] == '\\') { i += 2; continue; }
            if (code[i] == '"')
            {
                if (verbatim && i + 1 < code.Length && code[i + 1] == '"') { i += 2; continue; }
                return i + 1;
            }
            i++;
        }
        return code.Length;
    }

    /// <summary>
    /// Removes <c>//</c> and <c>/* */</c> comments while preserving newlines (so reported line
    /// numbers stay right) and leaving string literals intact.
    /// </summary>
    private static string StripComments(string code)
    {
        var sb = new StringBuilder(code.Length);
        var i = 0;
        while (i < code.Length)
        {
            var c = code[i];
            if (c == '"')
            {
                var end = SkipString(code, i);
                sb.Append(code, i, end - i);
                i = end;
                continue;
            }
            if (c == '/' && i + 1 < code.Length && code[i + 1] == '/')
            {
                while (i < code.Length && code[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < code.Length && code[i + 1] == '*')
            {
                var end = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                var stop = end < 0 ? code.Length : end + 2;
                for (var k = i; k < stop; k++)
                    if (code[k] == '\n') sb.Append('\n');
                i = stop;
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
