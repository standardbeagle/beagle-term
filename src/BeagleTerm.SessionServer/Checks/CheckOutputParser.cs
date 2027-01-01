using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Checks;

/// <summary>Which tools' output shapes a run is read for. A package script or <c>make</c> may run any of them.</summary>
[Flags]
internal enum CheckParserFamilies
{
    None = 0,
    /// <summary>MSBuild / dotnet build / dotnet test (VSTest and Microsoft.Testing.Platform summaries).</summary>
    Dotnet = 1,
    /// <summary>tsc, vitest, jest, eslint (stylish), svelte-check.</summary>
    Js = 2,
    Cargo = 4,
    Go = 8,
    /// <summary>pytest, ruff, mypy.</summary>
    Python = 16,
    /// <summary>gcc/clang-style <c>file:line:col: error: message</c>.</summary>
    Generic = 32,
    All = Dotnet | Js | Cargo | Go | Python | Generic,
}

/// <summary>
/// Reads a check's output one plain line at a time (<see cref="CheckLineAssembler"/>) and keeps what it
/// says: diagnostics, failed tests, and the tool's own summary counts. The build/test/compile-error rules
/// that used to live in the window are ported here, and grown to the shapes each
/// tool really prints.
///
/// <para>
/// Bounded: diagnostics and failed tests stop at <see cref="CheckLimits"/> (the counts keep counting, and
/// <see cref="Truncated"/> says so); each field is clipped; a pattern that takes too long on a hostile line
/// costs time linear in its length (<see cref="Opts"/>: the non-backtracking engine, and a line is at most
/// <see cref="CheckLineAssembler.MaxLineChars"/>). Diagnostics are de-duplicated — MSBuild prints every error
/// again in its summary.
/// </para>
/// <para>
/// With a <c>json-lines</c> field map (a config recognizer's parser, docs/features/project-config.md) every line
/// that is a JSON object is read through the map instead: a line with the <c>test</c> field is a test outcome,
/// one with <c>message</c> a diagnostic. Other lines are ignored.
/// </para>
/// </summary>
internal sealed class CheckOutputParser(CheckParserFamilies families, IReadOnlyDictionary<string, string>? jsonFields = null)
{
    /// <summary>
    /// Every pattern runs on the non-backtracking engine, so a hostile line costs time linear in its length and
    /// needs no budget. A wall-clock match timeout used to bound it, and it dropped ordinary lines: 50ms is
    /// shorter than a pattern's first match (compile and JIT) and than a descheduled thread on a loaded host,
    /// and a timed-out line was skipped whole — the first error of a build went missing exactly when the
    /// machine was busiest.
    /// </summary>
    private const RegexOptions Opts = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    private static Pattern R(string pattern, RegexOptions extra = RegexOptions.None) => new(pattern, extra);

    /// <summary>
    /// A pattern whose automaton is built at its first match. Each one keeps about a quarter of a megabyte for the
    /// daemon's life, and a host that runs one tool's checks needs a handful of them.
    /// </summary>
    internal sealed class Pattern(string pattern, RegexOptions extra)
    {
        private readonly Lazy<Regex> _regex = new(() => new Regex(pattern, Opts | extra));

        internal bool Built => _regex.IsValueCreated;
        public Match Match(string line) => _regex.Value.Match(line);
        public bool IsMatch(string line) => _regex.Value.IsMatch(line);
        public MatchCollection Matches(string line) => _regex.Value.Matches(line);
    }

    // --- MSBuild / tsc (non-pretty): File(line,col): error CODE: message [project]
    private static readonly Pattern ParenDiag = R(@"^\s*(?<file>[^\s(][^(]*?)\((?<line>\d+)(?:,(?<col>\d+))?(?:[,-]\d+)*\)\s*:\s*(?<sev>error|warning|info)\s*(?<code>[A-Za-z]+\d+)?\s*:\s*(?<msg>.*?)(?:\s+\[[^\]]+\])?\s*$", RegexOptions.IgnoreCase);
    // MSBUILD : error MSB1009: ..., CSC : error CS2001: ...
    private static readonly Pattern ToolDiag = R(@"^\s*(?<file>[^\s:]+?)\s*:\s*(?<sev>error|warning)\s+(?<code>[A-Z]+\d+)\s*:\s*(?<msg>.*?)(?:\s+\[[^\]]+\])?\s*$");
    private static readonly Pattern DotnetErrorCount = R(@"^\s*(?<n>\d+)\s+Error\(s\)\s*$");
    private static readonly Pattern DotnetWarningCount = R(@"^\s*(?<n>\d+)\s+Warning\(s\)\s*$");
    private static readonly Pattern DotnetTerminalSummary = R(@"^\s*Build (?:succeeded|failed)(?: with (?:(?<e>\d+) error\(s\))?(?: and )?(?:(?<w>\d+) warning\(s\))?)?", RegexOptions.IgnoreCase);
    // Failed!  - Failed:     1, Passed:    10, Skipped:     0, Total:    11, Duration: 2 s - App.Tests.dll
    private static readonly Pattern VsTestSummary = R(@"^\s*(?:Passed|Failed)!\s*-\s*Failed:\s*(?<f>\d+),\s*Passed:\s*(?<p>\d+),\s*Skipped:\s*(?<s>\d+)");
    // Test summary: total: 11, failed: 1, succeeded: 10, skipped: 0, duration: 2.1s
    private static readonly Pattern MtpSummary = R(@"^\s*Test summary:\s*total:\s*\d+,\s*failed:\s*(?<f>\d+),\s*succeeded:\s*(?<p>\d+),\s*skipped:\s*(?<s>\d+)", RegexOptions.IgnoreCase);
    // Classic VSTest: "  Failed App.Tests.MathTests.Adds [3 ms]"
    private static readonly Pattern VsTestFailed = R(@"^\s+Failed\s+(?<name>[^\s\[][^\[]*?)\s+\[[^\]]*\]\s*$");
    private static readonly Pattern MtpFailed = R(@"^\s*failed\s+(?<name>\S.*?)\s+\(\d[\d.]*\s*m?s\)\s*$");

    // --- tsc --pretty: src/a.ts:3:7 - error TS2322: message
    private static readonly Pattern TscPretty = R(@"^(?<file>(?:[A-Za-z]:)?[^\s:][^:]*?):(?<line>\d+):(?<col>\d+)\s+-\s+(?<sev>error|warning)\s+(?<code>TS\d+):\s*(?<msg>.*)$");
    private static readonly Pattern FoundErrors = R(@"^Found (?<n>\d+) errors?\b");
    // vitest
    private static readonly Pattern VitestTests = R(@"^\s*Tests\s+(?<body>.+?)\s*\((?<total>\d+)\)\s*$");
    private static readonly Pattern VitestFail = R(@"^\s*FAIL\s+(?<file>\S+)(?:\s+>\s+(?<name>.+?))?\s*$");
    // jest
    private static readonly Pattern JestTests = R(@"^\s*Tests:\s+(?<body>.+?),\s*\d+\s+total\s*$");
    private static readonly Pattern JestFailed = R(@"^\s+●\s+(?<name>.+?)\s*$");
    // eslint (stylish)
    private static readonly Pattern EslintFile = R(@"^(?<file>(?:[A-Za-z]:\\|/)\S.*?)\s*$");
    private static readonly Pattern EslintEntry = R(@"^\s+(?<line>\d+):(?<col>\d+)\s+(?<sev>error|warning)\s+(?<msg>.+?)(?:\s{2,}(?<code>[@\w/.-]+))?\s*$");
    private static readonly Pattern EslintSummary = R(@"[✖x]\s+\d+\s+problems?\s+\((?<e>\d+)\s+errors?,\s*(?<w>\d+)\s+warnings?\)");
    // svelte-check: a location line, then "Error: message (code)"; or the machine format.
    private static readonly Pattern BareLocation = R(@"^(?<file>(?:[A-Za-z]:)?[^\s:][^:]*?):(?<line>\d+):(?<col>\d+)\s*$");
    private static readonly Pattern SvelteMessage = R(@"^(?<sev>Error|Warn|Warning|Hint):\s+(?<msg>.+?)(?:\s+\((?<code>[\w-]+)\))?\s*$");
    private static readonly Pattern SvelteMachine = R(@"^\d+\s+(?<sev>ERROR|WARNING)\s+""(?<file>[^""]+)""\s+(?<line>\d+):(?<col>\d+)\s+""(?<msg>.*)""\s*$");
    private static readonly Pattern SvelteSummary = R(@"svelte-check found (?<e>\d+) errors? and (?<w>\d+) warnings?");

    // --- cargo / clippy: a header, then " --> file:line:col"
    private static readonly Pattern CargoHeader = R(@"^(?<sev>error|warning)(?:\[(?<code>[\w:]+)\])?:\s+(?<msg>.+)$");
    private static readonly Pattern CargoArrow = R(@"^\s*-->\s+(?<file>.+?):(?<line>\d+):(?<col>\d+)\s*$");
    private static readonly Pattern CargoTestResult = R(@"^test result: \w+\. (?<p>\d+) passed; (?<f>\d+) failed; (?<s>\d+) ignored");
    private static readonly Pattern CargoNoise = R(@"generated \d+ warnings?|test failed, to rerun");
    private static readonly Pattern CargoTestFailed = R(@"^test (?<name>\S+) \.\.\. FAILED\s*$");

    // --- go
    private static readonly Pattern GoDiag = R(@"^(?<file>(?:\./|[A-Za-z]:)?[^\s:]*\.go):(?<line>\d+):(?:(?<col>\d+):)?\s+(?<msg>.+)$");
    private static readonly Pattern GoTestLog = R(@"^\s+(?<file>[\w./\\-]+_test\.go):(?<line>\d+):\s+(?<msg>.+)$");
    private static readonly Pattern GoTestOutcome = R(@"^--- (?<what>FAIL|PASS|SKIP): (?<name>\S+)");

    // --- python
    private static readonly Pattern PytestSummary = R(@"^(?:=+\s+)?(?<body>\d+ (?:failed|passed|skipped|deselected|xfailed|xpassed|warnings?|errors?)\b[\w ,]*?)\s+in\s+[\d.]+s");
    private static readonly Pattern PytestFailed = R(@"^(?:FAILED|ERROR)\s+(?<loc>\S+?)(?:\s+-\s+(?<msg>.*))?\s*$");
    private static readonly Pattern PytestLocation = R(@"^(?<file>[^\s:]+\.py):(?<line>\d+):\s+(?<msg>\w*(?:Error|Exception|Failed)\b.*)$");
    // --tb=short names the place on a line of its own, and what went wrong on the "E" line after the last one.
    private static readonly Pattern PytestFrame = R(@"^(?<file>[^\s:]+\.py):(?<line>\d+):\s+in\s+\S");
    private static readonly Pattern PytestError = R(@"^E\s+(?<msg>\S.*)$");
    private static readonly Pattern Ruff = R(@"^(?<file>(?:[A-Za-z]:)?[^:\s][^:]*?):(?<line>\d+):(?<col>\d+):\s+(?<code>[A-Z]{1,4}\d{2,4})\s+(?:\[\*\]\s+)?(?<msg>.+)$");

    // --- generic: gcc/clang/mypy
    private static readonly Pattern GenericDiag = R(@"^(?<file>(?:[A-Za-z]:)?[^:\s][^:]*?):(?<line>\d+):(?:(?<col>\d+):)?\s*(?<sev>fatal error|error|warning)\s*:\s*(?<msg>.*?)(?:\s+\[(?<code>[\w-]+)\])?\s*$");

    private static readonly Pattern CountPart = R(@"(?<n>\d+)\s+(?<what>failed|passed|skipped|skip|todo|errors?|pending)\b", RegexOptions.IgnoreCase);

    private readonly HashSet<CheckDiagnostic> _seen = [];
    private readonly HashSet<string> _seenTests = new(StringComparer.Ordinal);
    private readonly List<CheckDiagnostic> _diagnostics = [];
    private readonly List<CheckFailedTest> _failedTests = [];
    private int _diagErrors, _diagWarnings;
    /// <summary>Of <see cref="_diagErrors"/>, the places where tests failed: pytest's totals count those tests as failed.</summary>
    private int _testErrors;
    private int? _sumErrors, _sumWarnings;
    private int _passed, _failed, _skipped;
    private bool _sawTestSummary;
    // Outcomes seen one test at a time (go test's --- PASS/FAIL/SKIP, json-lines test records), used when no
    // summary line gave the counts.
    private int _goPassed, _goFailed, _goSkipped;
    private string? _eslintFile;
    private (string File, int Line, int Col)? _location;
    private (string Sev, string? Code, string Msg)? _cargoPending;
    private (string File, int? Line)? _pytestFrame;

    /// <summary>Bumped whenever something a reader would show changed: the trigger for a throttled update.</summary>
    public int Version { get; private set; }
    public bool Truncated { get; private set; }
    public long LinesRead { get; private set; }

    private bool Has(CheckParserFamilies f) => (families & f) != 0;

    public void Line(string raw)
    {
        LinesRead++;
        var line = raw.TrimEnd();
        if (line.Length < 2)
        {
            FlushCargo();
            return;
        }
        Dispatch(line);
    }

    private void Dispatch(string line)
    {
        if (jsonFields is not null)
        {
            JsonLine(line);
            return;
        }
        Match m;
        if (Has(CheckParserFamilies.Cargo))
        {
            if (_cargoPending is { } pending && (m = CargoArrow.Match(line)).Success)
            {
                _cargoPending = null;
                AddDiag(m.Groups["file"].Value, Int(m, "line"), Int(m, "col"), pending.Sev, pending.Code, pending.Msg);
                return;
            }
            if ((m = CargoHeader.Match(line)).Success)
            {
                FlushCargo();
                var msg = m.Groups["msg"].Value;
                // Cargo's own wrap-up lines are not problems in the code.
                if (!msg.StartsWith("could not compile", StringComparison.Ordinal) && !msg.StartsWith("aborting due", StringComparison.Ordinal)
                    && !msg.StartsWith("build failed", StringComparison.Ordinal) && !CargoNoise.IsMatch(msg))
                    _cargoPending = (m.Groups["sev"].Value, Group(m, "code"), msg);
                return;
            }
            if ((m = CargoTestResult.Match(line)).Success) { AddTests(Int(m, "p"), Int(m, "f"), Int(m, "s")); return; }
            if ((m = CargoTestFailed.Match(line)).Success) { AddFailedTest(m.Groups["name"].Value); return; }
        }

        if (Has(CheckParserFamilies.Dotnet) || Has(CheckParserFamilies.Js))
        {
            if ((m = ParenDiag.Match(line)).Success)
            {
                AddDiag(m.Groups["file"].Value, Int(m, "line"), Int(m, "col"), m.Groups["sev"].Value, Group(m, "code"), m.Groups["msg"].Value);
                return;
            }
        }

        if (Has(CheckParserFamilies.Dotnet))
        {
            if ((m = VsTestSummary.Match(line)).Success || (m = MtpSummary.Match(line)).Success)
            {
                AddTests(Int(m, "p"), Int(m, "f"), Int(m, "s"));
                return;
            }
            if ((m = VsTestFailed.Match(line)).Success || (m = MtpFailed.Match(line)).Success) { AddFailedTest(m.Groups["name"].Value); return; }
            if ((m = DotnetErrorCount.Match(line)).Success) { SetSum(errors: Int(m, "n")); return; }
            if ((m = DotnetWarningCount.Match(line)).Success) { SetSum(warnings: Int(m, "n")); return; }
            if ((m = DotnetTerminalSummary.Match(line)).Success)
            {
                SetSum(errors: Int(m, "e") ?? 0, warnings: Int(m, "w") ?? 0);
                return;
            }
            if ((m = ToolDiag.Match(line)).Success)
            {
                var file = m.Groups["file"].Value;
                // "MSBUILD", "CSC", "EXEC": a tool's name, not a file.
                AddDiag(file.IndexOfAny(['.', '/', '\\']) >= 0 ? file : null, null, null, m.Groups["sev"].Value, m.Groups["code"].Value, m.Groups["msg"].Value);
                return;
            }
        }

        if (Has(CheckParserFamilies.Js))
        {
            if ((m = TscPretty.Match(line)).Success)
            {
                AddDiag(m.Groups["file"].Value, Int(m, "line"), Int(m, "col"), m.Groups["sev"].Value, m.Groups["code"].Value, m.Groups["msg"].Value);
                return;
            }
            if ((m = SvelteSummary.Match(line)).Success) { SetSum(errors: Int(m, "e"), warnings: Int(m, "w")); return; }
            if ((m = EslintSummary.Match(line)).Success) { SetSum(errors: Int(m, "e"), warnings: Int(m, "w")); return; }
            if ((m = VitestTests.Match(line)).Success) { AddTestsFromBody(m.Groups["body"].Value); return; }
            if ((m = JestTests.Match(line)).Success) { AddTestsFromBody(m.Groups["body"].Value); return; }
            if ((m = VitestFail.Match(line)).Success)
            {
                var file = m.Groups["file"].Value;
                AddFailedTest(m.Groups["name"].Success ? file + " > " + m.Groups["name"].Value : file, file: file);
                return;
            }
            if ((m = JestFailed.Match(line)).Success) { AddFailedTest(m.Groups["name"].Value); return; }
            if (_eslintFile is not null && (m = EslintEntry.Match(line)).Success)
            {
                AddDiag(_eslintFile, Int(m, "line"), Int(m, "col"), m.Groups["sev"].Value, Group(m, "code"), m.Groups["msg"].Value);
                return;
            }
            if ((m = SvelteMachine.Match(line)).Success)
            {
                AddDiag(m.Groups["file"].Value, Int(m, "line"), Int(m, "col"), m.Groups["sev"].Value, null, m.Groups["msg"].Value);
                return;
            }
            if (_location is { } loc && (m = SvelteMessage.Match(line)).Success)
            {
                _location = null;
                AddDiag(loc.File, loc.Line, loc.Col, m.Groups["sev"].Value, Group(m, "code"), m.Groups["msg"].Value);
                return;
            }
            if ((m = BareLocation.Match(line)).Success)
            {
                _location = (m.Groups["file"].Value, Int(m, "line") ?? 0, Int(m, "col") ?? 0);
                return;
            }
            if ((m = EslintFile.Match(line)).Success) { _eslintFile = m.Groups["file"].Value; return; }
        }

        if (Has(CheckParserFamilies.Go))
        {
            if ((m = GoTestOutcome.Match(line)).Success)
            {
                switch (m.Groups["what"].Value)
                {
                    case "FAIL": _goFailed++; AddFailedTest(m.Groups["name"].Value); break;
                    case "PASS": _goPassed++; break;
                    default: _goSkipped++; break;
                }
                Version++;
                return;
            }
            if ((m = GoTestLog.Match(line)).Success) { AddDiag(m.Groups["file"].Value, Int(m, "line"), null, CheckSeverities.Error, null, m.Groups["msg"].Value); return; }
            if ((m = GoDiag.Match(line)).Success) { AddDiag(m.Groups["file"].Value, Int(m, "line"), Int(m, "col"), CheckSeverities.Error, null, m.Groups["msg"].Value); return; }
        }

        if (Has(CheckParserFamilies.Python))
        {
            if ((m = PytestSummary.Match(line)).Success) { AddTestsFromBody(m.Groups["body"].Value); return; }
            if ((m = PytestFailed.Match(line)).Success)
            {
                var loc = m.Groups["loc"].Value;
                var sep = loc.IndexOf("::", StringComparison.Ordinal);
                AddFailedTest(loc, Group(m, "msg"), sep > 0 ? loc[..sep] : null);
                return;
            }
            if ((m = PytestLocation.Match(line)).Success) { AddTestError(m.Groups["file"].Value, Int(m, "line"), m.Groups["msg"].Value); return; }
            if ((m = PytestFrame.Match(line)).Success) { _pytestFrame = (m.Groups["file"].Value, Int(m, "line")); return; }
            if (_pytestFrame is { } frame && (m = PytestError.Match(line)).Success)
            {
                _pytestFrame = null;
                AddTestError(frame.File, frame.Line, m.Groups["msg"].Value);
                return;
            }
            if ((m = Ruff.Match(line)).Success) { AddDiag(m.Groups["file"].Value, Int(m, "line"), Int(m, "col"), CheckSeverities.Error, m.Groups["code"].Value, m.Groups["msg"].Value); return; }
        }

        if (Has(CheckParserFamilies.Python) || Has(CheckParserFamilies.Generic) || Has(CheckParserFamilies.Js))
        {
            if ((m = FoundErrors.Match(line)).Success) { SetSum(errors: Int(m, "n")); return; }
        }

        if (Has(CheckParserFamilies.Generic) || Has(CheckParserFamilies.Python))
        {
            if ((m = GenericDiag.Match(line)).Success)
                AddDiag(m.Groups["file"].Value, Int(m, "line"), Int(m, "col"), m.Groups["sev"].Value, Group(m, "code"), m.Groups["msg"].Value);
        }
    }

    /// <summary>Ends the stream: a cargo header still waiting for its location is kept without one.</summary>
    public void Finish() => FlushCargo();

    private static readonly System.Text.Json.JsonDocumentOptions JsonLineOptions = new() { MaxDepth = 16 };

    /// <summary>One output line through the json-lines field map. Anything that is not a JSON object is not a record.</summary>
    private void JsonLine(string line)
    {
        var t = line.TrimStart();
        if (t.Length == 0 || t[0] != '{') return;
        System.Text.Json.JsonDocument doc;
        try { doc = System.Text.Json.JsonDocument.Parse(t, JsonLineOptions); }
        catch (System.Text.Json.JsonException) { return; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return;
            string? S(string key) => jsonFields!.TryGetValue(key, out var path) && Find(root, path) is { } v ? TextOf(v) : null;
            int? N(string key) => S(key) is { } x && int.TryParse(x, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;

            if (S("test") is { } test)
            {
                switch (S("outcome")?.Trim().ToLowerInvariant())
                {
                    case "failed" or "fail" or "failure" or "error":
                        _goFailed++;
                        AddFailedTest(test, S("message"), S("file"));
                        break;
                    case "passed" or "pass" or "ok" or "success":
                        _goPassed++;
                        Version++;
                        break;
                    case "skipped" or "skip" or "ignored" or "todo" or "pending":
                        _goSkipped++;
                        Version++;
                        break;
                }
                return;
            }
            if (S("message") is { } msg)
                AddDiag(S("file"), N("line"), N("col"), S("severity") ?? CheckSeverities.Error, S("code"), msg);
        }
    }

    /// <summary>A dotted path (<c>loc.file</c>) into an object; null when any step is missing.</summary>
    private static System.Text.Json.JsonElement? Find(System.Text.Json.JsonElement root, string path)
    {
        var e = root;
        foreach (var part in path.Split('.'))
        {
            if (e.ValueKind != System.Text.Json.JsonValueKind.Object || !e.TryGetProperty(part, out e)) return null;
        }
        return e;
    }

    private static string? TextOf(System.Text.Json.JsonElement v) => v.ValueKind switch
    {
        System.Text.Json.JsonValueKind.String => v.GetString(),
        System.Text.Json.JsonValueKind.Number or System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => v.GetRawText(),
        _ => null,
    };

    private void FlushCargo()
    {
        if (_cargoPending is not { } p) return;
        _cargoPending = null;
        AddDiag(null, null, null, p.Sev, p.Code, p.Msg);
    }

    private void AddDiag(string? file, int? line, int? col, string severity, string? code, string msg)
    {
        var sev = CheckSeverities.Normalize(severity);
        var d = new CheckDiagnostic(
            CheckLimits.Clip(file, CheckLimits.MaxPathChars), line is > 0 ? line : null, col is > 0 ? col : null, sev,
            CheckLimits.Clip(code, CheckLimits.MaxCodeChars), CheckLimits.Clip(msg, CheckLimits.MaxMessageChars) ?? "");
        if (!_seen.Add(d))
            return;
        if (sev == CheckSeverities.Error) _diagErrors++;
        else if (sev == CheckSeverities.Warning) _diagWarnings++;
        if (_diagnostics.Count < CheckLimits.MaxDiagnostics) _diagnostics.Add(d);
        else Truncated = true;
        // The dedupe set is bounded too: past the cap only counts move, and those are what a reader sees.
        if (_seen.Count > CheckLimits.MaxDiagnostics * 20) _seen.Clear();
        Version++;
    }

    /// <summary>The place where a test failed. Once the totals are in, it is no error beside the failed test.</summary>
    private void AddTestError(string file, int? line, string msg)
    {
        var before = _diagErrors;
        AddDiag(file, line, null, CheckSeverities.Error, null, msg);
        _testErrors += _diagErrors - before;
    }

    /// <summary>
    /// Whether this reads the tests of a tool from its output. Of any other (playwright, mocha, ctest, gradle, what make runs) no test
    /// seen says nothing about whether one ran.
    /// </summary>
    internal static bool ReadsTestsOf(string? tool) => tool is "dotnet" or "tman" or "vitest" or "jest" or "cargo" or "go" or "pytest";

    private void AddFailedTest(string name, string? message = null, string? file = null)
    {
        var n = CheckLimits.Clip(name, CheckLimits.MaxNameChars);
        if (n is null || !_seenTests.Add(n)) return;
        if (_failedTests.Count < CheckLimits.MaxFailedTests)
            _failedTests.Add(new CheckFailedTest(n, CheckLimits.Clip(message, CheckLimits.MaxMessageChars), CheckLimits.Clip(file, CheckLimits.MaxPathChars)));
        else Truncated = true;
        if (_seenTests.Count > CheckLimits.MaxFailedTests * 20) _seenTests.Clear();
        Version++;
    }

    private void AddTests(int? passed, int? failed, int? skipped)
    {
        _sawTestSummary = true;
        _passed += passed ?? 0;
        _failed += failed ?? 0;
        _skipped += skipped ?? 0;
        Version++;
    }

    /// <summary>"1 failed | 10 passed | 2 skipped", "1 failed, 10 passed", "2 failed, 10 passed, 1 error".</summary>
    private void AddTestsFromBody(string body)
    {
        int p = 0, f = 0, s = 0;
        var any = false;
        foreach (Match part in CountPart.Matches(body))
        {
            any = true;
            var n = int.Parse(part.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
            switch (part.Groups["what"].Value.ToLowerInvariant())
            {
                case "passed": p += n; break;
                case "failed" or "error" or "errors": f += n; break;
                default: s += n; break;
            }
        }
        if (any) AddTests(p, f, s);
    }

    private void SetSum(int? errors = null, int? warnings = null)
    {
        if (errors is { } e) _sumErrors = e;
        if (warnings is { } w) _sumWarnings = w;
        Version++;
    }

    private static int? Int(Match m, string group)
        => m.Groups[group] is { Success: true } g && int.TryParse(g.Value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;

    private static string? Group(Match m, string group) => m.Groups[group] is { Success: true, Length: > 0 } g ? g.Value : null;

    /// <summary>What has been read so far. Counts prefer the tool's own summary over what was seen line by line.</summary>
    public CheckCounts Counts
    {
        get
        {
            var errors = _sumErrors ?? (_sawTestSummary ? _diagErrors - _testErrors : _diagErrors);
            var warnings = _sumWarnings ?? _diagWarnings;
            int passed, failed, skipped;
            if (_sawTestSummary) (passed, failed, skipped) = (_passed, _failed, _skipped);
            else (passed, failed, skipped) = (_goPassed, Math.Max(_goFailed, _failedTests.Count), _goSkipped);
            return new CheckCounts(errors, warnings, passed, failed, skipped);
        }
    }

    /// <summary>The tool said how many tests failed; without it the count is what was seen line by line.</summary>
    public bool HasTestSummary => _sawTestSummary;
    public bool HasErrorSummary => _sumErrors is not null;
    public IReadOnlyList<CheckDiagnostic> Diagnostics => _diagnostics;
    public IReadOnlyList<CheckFailedTest> FailedTests => _failedTests;
}
