using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Structural guard against the flake classes this suite has actually suffered from. Each rule is a
/// source scan of <c>tests/BeagleTerm.Tests/**/*.cs</c> (comments and string literals stripped
/// first), and each is its own <c>[Fact]</c> so a failure names the rule. The failure message carries the
/// fix and the incident behind the rule; <c>.claude/rules/test-hygiene.md</c> keeps one line per rule.
///
/// <para>xUnit runs test collections in parallel (xunit.runner.json). A class with no
/// <c>[Collection]</c> is its own collection, and a <c>[Collection("X")]</c> with no matching
/// <c>[CollectionDefinition]</c> is an IMPLICIT collection: serial with itself, parallel with
/// everything else. Only a collection defined with <c>DisableParallelization = true</c> runs
/// alone — xUnit runs those after every parallel collection has finished, one at a time.</para>
///
/// <para>Existing violations live in <c>tools/lint/test-hygiene-allowlist.txt</c>, keyed by
/// <c>&lt;rule&gt;::&lt;relpath&gt;::&lt;normalized-text&gt;</c> (never a line number, so an
/// unrelated edit cannot shift a key). An entry that no longer matches anything fails the rule, so
/// the list only ever shrinks.</para>
/// </summary>
public class TestHygieneInvariantTests
{
    private const string AllowlistRelPath = "tools/lint/test-hygiene-allowlist.txt";
    private const string TestRootRelPath = "tests/BeagleTerm.Tests";

    [Fact]
    public void R1_EnvironmentMutation_RequiresSerialCollection()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        var callPattern = new Regex(@"\bEnvironment\s*\.\s*SetEnvironmentVariable\s*\(");

        foreach (var file in corpus.Files)
        {
            // One violation per owning class, not per call: the fix is class-level.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in callPattern.Matches(file.Skeleton))
            {
                if (file.ModuleInitializerSpans.Any(s => m.Index > s.Open && m.Index < s.Close))
                    continue; // runs once at assembly load, before any test

                var owner = corpus.OwnerOf(file, m.Index);
                if (owner is null)
                {
                    AddOnce(seen, violations, "R1", file, m.Index, "top-level code",
                        "Environment.SetEnvironmentVariable outside any class");
                    continue;
                }

                if (owner.IsTestClass || owner.EnclosingTestClass is not null)
                {
                    var testClass = owner.IsTestClass ? owner : owner.EnclosingTestClass!;
                    if (!corpus.IsSerial(testClass))
                        AddOnce(seen, violations, "R1", file, m.Index, $"class {testClass.Name}",
                            $"{testClass.Name} mutates the process environment but is not in a " +
                            "DisableParallelization collection" + corpus.DescribeCollection(testClass));
                    continue;
                }

                // A helper (no tests of its own): every test class that uses it inherits the mutation.
                foreach (var user in corpus.UsersOf(owner))
                {
                    if (corpus.IsSerial(user)) continue;
                    AddOnce(seen, violations, "R1", user.File, user.DeclStart,
                        $"class {user.Name} uses {owner.Name}",
                        $"{user.Name} uses {owner.Name}, which mutates the process environment, but is " +
                        "not in a DisableParallelization collection" + corpus.DescribeCollection(user));
                }
            }
        }

        AssertClean("R1", violations,
            "Environment variables are process-wide. Put the class in a collection defined with " +
            "[CollectionDefinition(\"X\", DisableParallelization = true)] (e.g. \"ProcessEnvironment\"), " +
            "or set the variable from a [ModuleInitializer] (runs once, before any test). Why: SocketPathBuilderTests " +
            "deleted the XDG_RUNTIME_DIR it had pointed the whole process at, and TerminalSocketTests and " +
            "EventBridgeDisposeTests, running beside it, failed.");
    }

    [Fact]
    public void R2_EveryCollection_HasADefinition()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var cls in corpus.Classes)
        {
            if (cls.CollectionArg is null) continue;
            var name = cls.CollectionName;
            if (name is null)
            {
                violations.Add(new Violation("R2", cls.File, cls.DeclStart,
                    $"class {cls.Name}", $"[Collection({cls.CollectionArg})] on {cls.Name} could not be resolved to a name"));
                continue;
            }
            if (!corpus.Definitions.ContainsKey(name))
                violations.Add(new Violation("R2", cls.File, cls.DeclStart, $"class {cls.Name}",
                    $"[Collection(\"{name}\")] on {cls.Name} has no [CollectionDefinition(\"{name}\")] — " +
                    "xUnit makes it an implicit collection that still runs in parallel with everything else"));
        }

        AssertClean("R2", violations,
            "Add a [CollectionDefinition(\"<name>\", DisableParallelization = true)] class (or without " +
            "DisableParallelization if the collection only needs to be serial with itself — say why).");
    }

    // An identifier mentioning "elapsed" (sw.Elapsed, elapsed, elapsedMs, sw.Elapsed.TotalSeconds,
    // sw.ElapsedMilliseconds) on the small side of a comparison. Applied to string-stripped text,
    // so a message like $"took {elapsed}" never matches.
    private static readonly Regex ElapsedUpperBound = new(
        @"\b\w*[Ee]lapsed\w*(?:\s*\.\s*\w+|\(\))*\s*<(?!<)" +
        @"|(?<![=<>\-])>=?\s*[\w.]*[Ee]lapsed\w*\b" +
        @"|\bAssert\s*\.\s*InRange\s*\([^;]*[Ee]lapsed");

    // Any DisableParallelization collection satisfies R3, not only "TimingSensitive": the starvation
    // comes from sibling collections running at once, and every serial collection runs alone.
    [Fact]
    public void R3_ElapsedUpperBound_RequiresSerialCollection()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            foreach (var st in file.Statements)
            {
                var text = file.Skeleton.Substring(st.Start, st.End - st.Start);
                if (!text.Contains("Assert", StringComparison.Ordinal)) continue;
                if (!Regex.IsMatch(text, @"\bAssert\s*\.")) continue;
                if (!ElapsedUpperBound.IsMatch(text)) continue;

                var owner = corpus.OwnerOf(file, st.Start);
                var testClass = owner is null ? null : owner.IsTestClass ? owner : owner.EnclosingTestClass ?? owner;
                if (testClass is not null && corpus.IsSerial(testClass)) continue;

                violations.Add(new Violation("R3", file, st.Start, file.KeyText(st),
                    "wall-clock upper bound asserted outside a serial collection" +
                    (testClass is null ? "" : $" ({testClass.Name})")));
            }
        }

        AssertClean("R3", violations,
            "Under full-suite load the thread pool stalls for 8-20s, so an upper bound on elapsed time fails " +
            "for reasons unrelated to the code: ConnectionTimeoutTests asserted < 2.5s and measured 13.7s. Report the " +
            "duration with PerfBudget.Check(name, elapsed, budget), which never fails, and assert a LOWER bound plus an " +
            "outcome only the mechanism under test can produce (ConnectionTimeoutTests.Bootstrap_ThatNeverCompletes). " +
            "[Collection(\"TimingSensitive\")] also satisfies this rule, but makes the whole suite wait for the class.");
    }

    // ReadLineAsync() counts only when the statement awaits it: `var read = r.ReadLineAsync();`
    // captures the task to be bounded later (typically by Task.WhenAny / WaitAsync).
    private static readonly Regex UnboundedAwait = new(
        @"\bawait\b[^;]*\bReadLineAsync\s*\(\s*\)|\bWaitForExit\s*\(\s*\)");
    private static readonly Regex BareTaskAwait = new(@"^await\s+[^;]*\.\s*Task$");
    private static readonly Regex HasBound = new(@"\.\s*WaitAsync\s*\(");

    [Fact]
    public void R4_UnboundedWait_RequiresABound()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            foreach (var st in file.Statements)
            {
                var text = file.Skeleton.Substring(st.Start, st.End - st.Start);
                var collapsed = Collapse(text);
                var unbounded = UnboundedAwait.IsMatch(text) || BareTaskAwait.IsMatch(collapsed);
                if (!unbounded || HasBound.IsMatch(text)) continue;

                violations.Add(new Violation("R4", file, st.Start, file.KeyText(st),
                    "unbounded wait: a missed message hangs the run instead of failing the test"));
            }
        }

        AssertClean("R4", violations,
            "Bound it on the same statement: .WaitAsync(TimeSpan) / a CancellationToken argument, or " +
            "WaitForExit(ms) and assert its result.");
    }

    private static readonly Regex ConnectionManagerSingleton = new(
        @"\b(?:WorkspaceConnectionManager|WslConnectionManager)\s*\.\s*Default\b");

    [Fact]
    public void R5_ConnectionManagerSingleton_RequiresSerialCollection()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in ConnectionManagerSingleton.Matches(file.Skeleton))
            {
                var owner = corpus.OwnerOf(file, m.Index);
                var testClass = owner is null ? null : owner.IsTestClass ? owner : owner.EnclosingTestClass ?? owner;
                if (testClass is not null && corpus.IsSerial(testClass)) continue;
                AddOnce(seen, violations, "R5", file, m.Index, $"class {testClass?.Name ?? "<top-level>"}",
                    "touches a static connection-manager singleton outside a serial collection" +
                    (testClass is null ? "" : corpus.DescribeCollection(testClass)));
            }
        }

        AssertClean("R5", violations,
            "WorkspaceConnectionManager.Default / WslConnectionManager.Default are process-wide: put the class in " +
            "[Collection(\"ConnectionManagerSingleton\")] (or another DisableParallelization collection), or construct " +
            "a private manager instead of using .Default.");
    }

    private static readonly Regex ClearAllSqlitePools = new(@"\bClearAllPools\s*\(");

    // ClearAllPools() clears every Microsoft.Data.Sqlite pool in the process, and a pool Clear() that
    // lands while another thread is activating a pooled connection disposes that connection's native
    // handle: the other test's Open() succeeds and its first command throws ObjectDisposedException.
    // (Microsoft.Data.Sqlite marks the connection active before it records the owner, so it reads as leaked.)
    [Fact]
    public void R6_ClearAllSqlitePools_RequiresSerialCollection()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in ClearAllSqlitePools.Matches(file.Skeleton))
            {
                var owner = corpus.OwnerOf(file, m.Index);
                var testClass = owner is null ? null : owner.IsTestClass ? owner : owner.EnclosingTestClass ?? owner;
                if (testClass is not null && corpus.IsSerial(testClass)) continue;
                AddOnce(seen, violations, "R6", file, m.Index, $"class {testClass?.Name ?? "<top-level>"}",
                    "clears every SQLite connection pool in the process outside a serial collection" +
                    (testClass is null ? "" : corpus.DescribeCollection(testClass)));
            }
        }

        AssertClean("R6", violations,
            "SqliteConnection.ClearAllPools() clears every pool in the process and can dispose a handle another test is " +
            "opening: that test's Open() succeeds and its first command throws ObjectDisposedException " +
            "'SQLitePCL.sqlite3' (AttachmentTests, once). Open the test's own " +
            "connections with Pooling=False (closing them then releases the file), or clear only your own pool " +
            "with SqliteConnection.ClearPool(conn); otherwise put the class in a DisableParallelization collection.");
    }

    private static readonly Regex RealStateConstructor = new(
        @"\bnew\s+(?:[A-Za-z_][\w]*\s*\.\s*)*(?<type>SessionServer|SessionStore)\s*\(\s*\)");

    // The parameterless constructors of these two open the developer's REAL state: SessionStore()
    // ~/.config/beagleterm/sessions.db, and the production daemon SessionServer() its
    // desktops.db (migrated on open) and transcripts. A test run
    // migrated the live databases this way, and once a newer build had moved desktops.db past this
    // tree's schema every in-process suite failed at fixture setup. Not allowlistable in spirit:
    // use TempStore.Create(), a path overload, or SessionServer.CreateIsolatedForTests().
    [Fact]
    public void R7_RealStateConstructors_AreNeverUsedByTests()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in RealStateConstructor.Matches(file.Skeleton))
            {
                var owner = corpus.OwnerOf(file, m.Index);
                AddOnce(seen, violations, "R7", file, m.Index, $"class {owner?.Name ?? "<top-level>"}",
                    $"constructs new {m.Groups["type"].Value}() — the developer's real state");
            }
        }

        AssertClean("R7", violations,
            "Never construct SessionStore() or SessionServer() with no arguments in a test: each opens " +
            "(and the stores migrate) the developer's real files. Test runs migrated the live databases this way, and once " +
            "a newer build had moved desktops.db past this tree's schema, every in-process suite failed at fixture setup. " +
            "Do not allowlist it. Use TempStore.Create() / a temp path overload, or " +
            "BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests() for an in-process remote-mode daemon.");
    }

    // What reaches the developer's REAL control socket and its discovery file (control.json in the state directory):
    // a ServiceContainer that makes a control socket, a ControlSocket, any ControlSocketInfo call. Each names the
    // paths it uses (`paths:`, from Helpers/PrivatePaths) or says it makes no socket (`controlSocket: false`).
    private static readonly Regex RealControlState = new(
        @"\bnew\s+(?<type>ServiceContainer|ControlSocket)\s*\(|\bControlSocketInfo\s*\.\s*(?<type>\w+)\s*\(");

    [Fact]
    public void R7_TheRealControlSocketFile_IsNeverUsedByTests()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            foreach (var st in file.Statements)
            {
                var text = file.Skeleton.Substring(st.Start, st.End - st.Start);
                var m = RealControlState.Match(text);
                if (!m.Success) continue;
                if (text.Contains("paths:", StringComparison.Ordinal)) continue;
                if (m.Groups["type"].Value == "ServiceContainer" && text.Contains("controlSocket: false", StringComparison.Ordinal)) continue;
                violations.Add(new Violation("R7", file, st.Start, file.KeyText(st),
                    $"{m.Value.Trim()} without paths: reads or writes the developer's real control.json"));
            }
        }

        AssertClean("R7", violations,
            "A test never reaches the real control socket or its discovery file (control.json): two tests doing it race, " +
            "and each overwrites the developer's. Pass `paths: PrivatePaths.Create(...)` to ServiceContainer, ControlSocket " +
            "and ControlSocketInfo, or `controlSocket: false` to a ServiceContainer that needs none.");
    }

    // A literal TimeSpan, or a bare millisecond count, shorter than the hang bound.
    private static readonly Regex LiteralSpan = new(
        @"^\s*TimeSpan\s*\.\s*From(?<unit>Milliseconds|Seconds|Minutes)\s*\(\s*(?<n>[0-9][0-9_]*(?:\.[0-9]+)?)\s*\)\s*$");
    private static readonly Regex LiteralMs = new(@"^\s*(?<n>[0-9][0-9_]*)\s*$");
    // The wait primitives, and which argument is their timeout. Only that argument counts: a timeout
    // handed to the code under test (`hub.CallAsync(..., 100ms).WaitAsync(Bound)`, a production API
    // that happens to be called WaitAsync(name, timeout)) is the mechanism's input, not a limit on
    // the test.
    private static readonly (Regex Call, int Arg)[] WaitPrimitives =
    [
        (new Regex(@"\.\s*WaitAsync\s*\("), 0),
        (new Regex(@"\.\s*(?:Wait|WaitOne|WaitForExit|Join)\s*\("), 0),
        (new Regex(@"\bSpinUntil\s*\("), 1),
        (new Regex(@"\.\s*CancelAfter\s*\("), 0),
        (new Regex(@"\bnew\s+CancellationTokenSource\s*\("), 0),
    ];
    // `static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);` — a per-class bound under another name.
    private static readonly Regex BoundField = new(
        @"\bTimeSpan\s+\w*(?:Bound|Timeout|Wait)\w*\s*=\s*(?<v>TimeSpan\s*\.[^;]*)$");
    // Short waits that cannot fail because a machine is slow: a slow machine makes them pass.
    private static readonly Regex NegativeWait = new(
        @"\bAssert\s*\.\s*Throws(?:Any)?Async\s*<\s*(?:System\s*\.\s*)?(?:TimeoutException|OperationCanceledException|TaskCanceledException)\s*>" +
        @"|\bAssert\s*\.\s*False\s*\(|\bAssert\s*\.\s*Null\s*\(|\bTask\s*\.\s*WhenAny\s*\(");
    private static readonly Regex TryOpen = new(@"\btry\s*\{\s*$");
    private static readonly Regex CatchNext = new(@"^\s*\}\s*catch\b");
    private static readonly Regex AnyLiteralSpan = new(
        @"\bTimeSpan\s*\.\s*From(?<unit>Milliseconds|Seconds|Minutes)\s*\(\s*(?<n>[0-9][0-9_]*(?:\.[0-9]+)?)\s*\)");

    private static double? LiteralSeconds(string unit, string n)
    {
        if (!double.TryParse(n.Replace("_", ""), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v)) return null;
        return unit switch { "Milliseconds" => v / 1000, "Seconds" => v, "Minutes" => v * 60, _ => null };
    }

    private static double? ArgSeconds(string arg)
    {
        var span = LiteralSpan.Match(arg);
        if (span.Success) return LiteralSeconds(span.Groups["unit"].Value, span.Groups["n"].Value);
        var ms = LiteralMs.Match(arg);
        return ms.Success ? LiteralSeconds("Milliseconds", ms.Groups["n"].Value) : null;
    }

    /// <summary>The top-level arguments of the call whose `(` is at <paramref name="open"/>.</summary>
    private static List<string> CallArgs(string text, int open)
    {
        var args = new List<string>();
        var depth = 0;
        var start = open + 1;
        for (var i = open; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}')
            {
                if (--depth == 0) { args.Add(text[start..i]); return args; }
            }
            else if (c == ',' && depth == 1) { args.Add(text[start..i]); start = i + 1; }
        }
        return args;
    }

    // A wait for an outcome is bounded by TestTimeouts.Hang (it fails only when the outcome is never
    // coming), and a duration someone cares about is a PerfBudget (it reports and never fails). A
    // short literal as the timeout of a wait, an elapsed-time upper bound, or a short per-class
    // Bound/Timeout field is neither: it is a limit the machine's load decides.
    [Fact]
    public void R8_ShortLiteralTimeout_InAWaitOrAssertion()
    {
        var hangSeconds = TimeSpan.FromMinutes(2).TotalSeconds;
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            if (file.RelPath.EndsWith("/Helpers/TestTimeouts.cs", StringComparison.Ordinal)) continue;
            foreach (var st in file.Statements)
            {
                var text = file.Skeleton.Substring(st.Start, st.End - st.Start);
                if (text.Contains("PerfBudget", StringComparison.Ordinal)) continue;

                double? shortest = null;
                void Consider(double? secs)
                {
                    if (secs is { } v && v < hangSeconds) shortest = Math.Min(shortest ?? double.MaxValue, v);
                }

                var field = BoundField.Match(text);
                if (field.Success) Consider(ArgSeconds(field.Groups["v"].Value));

                if (!NegativeWait.IsMatch(text))
                {
                    // `try { await x.WaitAsync(5s); } catch { }` — a best-effort cleanup wait, never a verdict.
                    var before = file.Skeleton.Substring(Math.Max(0, st.Start - 40), Math.Min(40, st.Start));
                    var after = file.Skeleton.Substring(st.End + 1, Math.Min(40, file.Skeleton.Length - st.End - 1));
                    var cleanup = TryOpen.IsMatch(before) && CatchNext.IsMatch(after);
                    if (!cleanup)
                        foreach (var (call, arg) in WaitPrimitives)
                            foreach (Match m in call.Matches(text))
                            {
                                var args = CallArgs(text, m.Index + m.Length - 1);
                                if (arg < args.Count) Consider(ArgSeconds(args[arg]));
                            }

                    // An elapsed-time upper bound against a literal (R3's pattern): a budget, not a verdict.
                    if (Regex.IsMatch(text, @"\bAssert\s*\.") && ElapsedUpperBound.IsMatch(text))
                        foreach (Match m in AnyLiteralSpan.Matches(text))
                            Consider(LiteralSeconds(m.Groups["unit"].Value, m.Groups["n"].Value));
                }

                if (shortest is null) continue;
                violations.Add(new Violation("R8", file, st.Start, file.KeyText(st),
                    $"a {shortest:0.###}s literal limit on a wait or an elapsed time: the machine's load decides this test"));
            }
        }

        AssertClean("R8", violations,
            "A wait for an outcome takes TestTimeouts.Hang (fails only if the outcome never comes). A duration worth " +
            "watching is PerfBudget.Check(name, elapsed, budget) (reports, never fails). A test ABOUT time drives a " +
            "FakeTimeProvider / CompressedTimeProvider. A short wait that proves something did NOT happen is fine — " +
            "write it as Assert.False(...), Assert.Null(...), Assert.ThrowsAsync<TimeoutException>, or Task.WhenAny.");
    }

    // ------------------------------------------------------------------ R9: private temp directories

    // A test that needs disk takes its own random, 0700 directory and removes it however the test ends:
    // TestTempDir (C#), createTestTempDir (vitest), testTempDir (Playwright), t.TempDir() (Go). A test
    // never computes a path into the SHARED temp directory: no GetTempPath()/tmpdir()/os.TempDir(), no
    // GetTempFileName, no "/tmp" literal, no fixed name there, and so no listing, glob or socket there.
    // The CI runners' shared /tmp held ~4,500 test leftovers, and a test that listed it failed on them.
    //
    // Each language has two patterns, NAMES and LITERALS, both matched against the code with comments
    // stripped and strings kept (an interpolation hole is part of its literal). A call that makes a temp directory INSIDE a directory the test already owns
    // (`os.MkdirTemp(t.TempDir(), "x")`, `mkdtempSync(join(dir.path, "x-"))`) is not shared temp, so
    // mkdtemp is only flagged where its parent is the shared one (Go's `""`; TS's tmpdir()/e2eTmpdir() are
    // caught as names).
    // NamesInCode: match NAMES with strings kept (C#/TS: an interpolation hole is part of its literal, so a
    // `$"{Path.GetTempPath()}"` would vanish from the skeleton); Go has no interpolation, so its names are
    // matched against the skeleton and a skip message that merely says "os.TempDir" is not code.
    private sealed record TempPatterns(Regex Names, Regex Literals, bool NamesInCode = true);

    private static readonly TempPatterns CsSharedTemp = new(
        // A method group (`Func<string> f = Path.GetTempPath;`) counts as much as a call.
        new Regex(@"\b(?<what>GetTempPath|GetTempFileName|CreateTempSubdirectory)\b"),
        new Regex(@"(?<what>""/tmp)(?=[/""])|\bGetEnvironmentVariable\s*\(\s*(?<what>""(?:TMPDIR|TEMP|TMP)"")\s*\)"));

    private static readonly TempPatterns TsSharedTemp = new(
        // e2eTmpdir() is the Playwright run root, or the bare temp directory outside the runner.
        new Regex(@"(?<![\w$])(?<what>tmpdir|e2eTmpdir)\s*\(|\bos\s*\.\s*(?<what>tmpdir)\b|\b(?<what>process\s*\.\s*env\s*\.\s*(?:TMPDIR|TEMP|TMP))\b"),
        new Regex(@"(?<what>['""`]/tmp)(?=[/'""`])|(?<what>process\s*\.\s*env\s*\[\s*['""`](?:TMPDIR|TEMP|TMP)['""`]\s*\])"));

    private static readonly TempPatterns GoSharedTemp = new(
        new Regex(@"\b(?<what>os\.TempDir)\b"),
        new Regex(@"\b(?<what>os\.MkdirTemp|os\.CreateTemp|ioutil\.TempDir|ioutil\.TempFile)\s*\(\s*""""\s*,|(?<what>[""`]/tmp)(?=[/""`])" +
                  @"|\bos\.(?:Getenv|LookupEnv)\s*\(\s*(?<what>""(?:TMPDIR|TEMP|TMP)"")\s*\)"),
        NamesInCode: false);

    private static IEnumerable<Match> SharedTempMatches(TempPatterns patterns, SourceFile file) =>
        patterns.Names.Matches(patterns.NamesInCode ? file.Code : file.Skeleton).Concat(patterns.Literals.Matches(file.Code)).OrderBy(m => m.Index);

    /// <summary>The one place per tree that may touch the shared temp directory: the helper that makes private ones.</summary>
    private static readonly string[] TempHelpers =
    [
        "tests/BeagleTerm.Tests/Helpers/TestTemp.cs",
        "tests/BeagleTerm.Tests/Hygiene/TestHygieneInvariantTests.cs",
        "tests/BeagleTerm.Tests/Utilities/ShortSocketDir.cs",
        "src/BeagleTerm.Frontend/src/test-setup/temp-dir.ts",
        "tests/playwright/fixtures/temp.ts",
        "tools/bctl/shortdir_test.go", // shortTempDir ALONE (its test is shortdir_fit_test.go, under the rule)
    ];

    private const string R9Remedy =
        "Take the test's own directory and keep everything it writes inside it: `using var dir = TestTempDir.Create(\"x\")` " +
        "(C#), `const dir = useTestTempDir()` (vitest, src/test-setup/temp-dir.ts), `testTempDir(testInfo)` (Playwright, " +
        "fixtures/temp.ts), `t.TempDir()` (Go; `shortTempDir(t)` for a socket). A product location goes through BeagleTermPaths, which the test host already " +
        "points at its private root. A fake path that is never opened is a neutral one (\"/work/x\"), not /tmp. A path on a " +
        "remote host is made there with `mktemp -d` and removed. Why: the CI runners' shared /tmp held about 4,500 test " +
        "leftovers, and a test that listed it failed five runs in a row. An entry in the allowlist covers a whole class or " +
        "file, so a second use there goes unseen.";

    [Fact]
    public void R9_DotnetTests_NeverUseTheSharedTempDirectory()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            if (TempHelpers.Contains(file.RelPath)) continue;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in SharedTempMatches(CsSharedTemp, file))
            {
                var owner = corpus.OwnerOf(file, m.Index);
                AddOnce(seen, violations, "R9", file, m.Index, $"class {owner?.Name ?? "<top-level>"}",
                    $"{m.Groups["what"].Value.TrimStart('"')} — a path into the shared temp directory");
            }
        }
        AssertClean("R9", violations, R9Remedy);
    }

    [Fact]
    public void R9_VitestTests_NeverUseTheSharedTempDirectory() =>
        AssertTreeClean("R9-vitest", "src/BeagleTerm.Frontend/src", TsSharedTemp,
            rel => rel.EndsWith(".test.ts", StringComparison.Ordinal) || rel.EndsWith(".test.js", StringComparison.Ordinal)
                || rel.Contains("/test-setup/", StringComparison.Ordinal) || rel.Contains("/__tests__/", StringComparison.Ordinal));

    [Fact]
    public void R9_PlaywrightTests_NeverUseTheSharedTempDirectory() =>
        AssertTreeClean("R9-playwright", "tests/playwright", TsSharedTemp,
            rel => rel.EndsWith(".ts", StringComparison.Ordinal) || rel.EndsWith(".js", StringComparison.Ordinal)
                || rel.EndsWith(".mjs", StringComparison.Ordinal));

    [Fact]
    public void R9_GoTests_NeverUseTheSharedTempDirectory() =>
        AssertTreeClean("R9-go", "tools", GoSharedTemp, rel => rel.EndsWith("_test.go", StringComparison.Ordinal));

    // `Path.Combine(TestTemp.Root, "name", ...)` / `Path.Join(...)` with every other component a literal.
    // The run root is one per run, and under a wrapper (scripts/run-tests.ps1) every test host of that run
    // shares it — a rerun beside the run it repeats, two halves of a split suite — as does every parallel
    // class of one host. A path made only of literals is the same path in all of them: one deletes the
    // directory another is writing. (From #604, which checked the same under the bare temp directory, now
    // R9 itself.) A Guid, a pid or a TestTempDir in any component makes the path the test's own.
    private static readonly Regex RunRootPathCall = new(
        @"\bPath\s*\.\s*(?:Combine|Join)\s*\(\s*TestTemp\s*\.\s*Root\s*,");
    private static readonly Regex PlainLiteral = new(@"^\s*@?""[^""]*""\s*$");

    // The same under the shared temp directory, statement by statement: R9 keys a class, so without this an
    // allowlisted class could gain a fixed name unseen.
    // `Path.Combine(Path.GetTempPath(), "name"` with the name a bare literal: the same path in every run.
    private static readonly Regex FixedTempName = new(
        @"\bPath\s*\.\s*(?:Combine|Join)\s*\(\s*Path\s*\.\s*GetTempPath\s*\(\s*\)\s*,\s*@?""[^""]*""\s*(?=[,)])");

    // A literal "/tmp/..." with no interpolation hole, written straight to disk or kept in a variable
    // the test then writes or creates: the same shared path in every run, spelled out instead of
    // asked for. A "/tmp/..." that is only data (a URI, an expected string) is never written and is not flagged.
    private const string TmpLiteral = @"\$?@?""/tmp/[^""{]*""";
    private static readonly Regex WritesFixedTmpLiteral = new(
        @"\b(?:File\s*\.\s*(?:Write|Append|Create|Copy|Move|Open)\w*|Directory\s*\.\s*CreateDirectory)\s*\(\s*(?:[^,()]+,\s*)?" + TmpLiteral);
    private static readonly Regex AssignsFixedTmpLiteral = new(
        @"\b(?<v>[A-Za-z_]\w*)\s*=\s*" + TmpLiteral + @"\s*;");

    [Fact]
    public void R9_FixedNames_UnderTheRunRootOrTheSharedTemp()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in FixedTempName.Matches(file.Code))
            {
                var st = file.Statements.FirstOrDefault(s => s.Start <= m.Index && m.Index < s.End);
                var key = st.End > st.Start ? file.KeyText(st) : Collapse(m.Value);
                AddOnce(seen, violations, "R9-fixed", file, m.Index, key,
                    "a fixed name under the system temp directory — every run shares it");
            }
            foreach (Match m in WritesFixedTmpLiteral.Matches(file.Code))
                AddFixedTmp(file, seen, violations, m.Index, m.Value);
            foreach (Match m in AssignsFixedTmpLiteral.Matches(file.Code))
            {
                var v = Regex.Escape(m.Groups["v"].Value);
                var written = new Regex(
                    $@"\b(?:File\s*\.\s*(?:Write|Append|Create|Copy|Move|Open)\w*|Directory\s*\.\s*CreateDirectory)\s*\(\s*(?:[^,()]+,\s*)?{v}\s*[,)]");
                if (written.IsMatch(file.Skeleton[(m.Index + m.Length)..]))
                    AddFixedTmp(file, seen, violations, m.Index, m.Value);
            }
            foreach (var st in file.Statements)
            {
                var code = file.Code.Substring(st.Start, st.End - st.Start);
                foreach (Match m in RunRootPathCall.Matches(code))
                {
                    var args = CallArgs(code, code.IndexOf('(', m.Index + "Path".Length));
                    if (args.Count < 2 || !args.Skip(1).All(a => PlainLiteral.IsMatch(a))) continue;
                    violations.Add(new Violation("R9-fixed", file, st.Start, file.KeyText(st),
                        $"a fixed path under the run's temp root ({string.Join(", ", args.Skip(1).Select(a => a.Trim()))}): " +
                        "every test host and class beside this one uses the same path"));
                    break;
                }
            }
        }

        static void AddFixedTmp(SourceFile file, HashSet<string> seen, List<Violation> violations, int index, string text)
        {
            var st = file.Statements.FirstOrDefault(s => s.Start <= index && index < s.End);
            var key = st.End > st.Start ? file.KeyText(st) : Collapse(text);
            AddOnce(seen, violations, "R9-fixed", file, index, key,
                "a fixed /tmp path the test writes — every run shares it");
        }

        AssertClean("R9-fixed", violations,
            "A path made only of literals is the same path for every test host and class of the run, or for every run on the " +
            "machine: one deletes what another is writing. Give each use its own path: TestTempDir.Create(\"prefix\"), or TestTemp.NewPath(\"prefix-\") (not created), " +
            "removed when the test is done. A log a failure needs goes under the tree's test-results/, which the run keeps.");
    }

    /// <summary>Scans one tree's test files (comments stripped, literals kept); the key is per file.</summary>
    private static void AssertTreeClean(string rule, string treeRel, TempPatterns pattern, Func<string, bool> isTestFile)
    {
        var root = Path.Combine(Corpus.RepoRoot, treeRel.Replace('/', Path.DirectorySeparatorChar));
        var violations = new List<Violation>();
        var scanned = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(Corpus.RepoRoot, path).Replace('\\', '/');
            if (rel.Contains("/node_modules/", StringComparison.Ordinal) || rel.Contains("/dist/", StringComparison.Ordinal)
                || rel.Contains("/test-results/", StringComparison.Ordinal) || rel.Contains("/playwright-report/", StringComparison.Ordinal)
                || rel.Contains("/cli-apps/.programs/", StringComparison.Ordinal)) // the programs cli-apps/setup.sh installs
                continue;
            if (!isTestFile(rel) || TempHelpers.Contains(rel)) continue;
            scanned++;
            var stripped = SourceStrippers.For(path, File.ReadAllText(path));
            var file = new SourceFile { RelPath = rel, Code = stripped.Code, Skeleton = stripped.Skeleton };
            var m = SharedTempMatches(pattern, file).FirstOrDefault();
            if (m is not null)
                violations.Add(new Violation(rule, file, m.Index, "file",
                    $"{m.Groups["what"].Value.TrimStart('\'', '"', '`')} — a path into the shared temp directory"));
        }
        Assert.True(scanned > 0, $"{rule}: no test files found under {treeRel}; the scan no longer matches the tree");
        AssertClean(rule, violations, R9Remedy);
    }

    // `x = new SessionServer(...)`, `x = SessionServer.CreateIsolatedForTests()`, `x = IsolatedDaemon.Create()`.
    private static readonly Regex TestDaemonCreated = new(
        @"(?<!\busing\s+(?:var\s+)?)\b(?:var\s+)?(?<v>[A-Za-z_]\w*)\s*=\s*(?:new\s+(?:[\w.]+\.)?SessionServer\s*\(" +
        @"|(?:[\w.]+\.)?SessionServer\s*\.\s*Create(?:IsolatedForTests|SuccessorForTests)\s*\(|IsolatedDaemon\s*\.\s*Create\s*\()");

    // A test daemon's private state root goes only with its DisposeAsync. SessionEnvironmentContractTests
    // built one per test and its DisposeAsync tore down the client, the managers and its own temp dir —
    // never the daemon — so every run left twelve roots (~560 KB each) in the temp directory.
    [Fact]
    public void R10_TestDaemons_AreDisposed()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            var sk = file.Skeleton;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in TestDaemonCreated.Matches(sk))
            {
                var v = Regex.Escape(m.Groups["v"].Value);
                // Disposed here, or handed on (an argument, a return, an assignment) to whatever owns it from then on.
                if (Regex.IsMatch(sk, $@"\b{v}\s*!?\??\s*\.\s*DisposeAsync\b")) continue;
                if (Regex.IsMatch(sk[(m.Index + m.Length)..], $@"(?:[(,]\s*{v}\s*[,)]|\breturn\s+{v}\b|=>\s*{v}\b|(?<![=!<>])=\s*{v}\s*[,;}}\r\n])")) continue;
                var owner = corpus.OwnerOf(file, m.Index);
                AddOnce(seen, violations, "R10", file, m.Index, $"class {owner?.Name ?? "<top-level>"}::{m.Groups["v"].Value}",
                    $"a test daemon in `{m.Groups["v"].Value}` is never disposed — its state root stays in the temp directory");
            }
        }

        AssertClean("R10", violations,
            "Dispose every in-process daemon a test makes: `await using var server = ...`, or `await _server.DisposeAsync()` " +
            "in the class's DisposeAsync. Its state root (desktops.db, transcripts, ...) is removed only there: " +
            "SessionEnvironmentContractTests disposed everything but the daemon, and every run left twelve roots of ~560 KB.");
    }

    private static readonly Regex CompiledPath = new(@"\bCallerFilePath(?:Attribute)?\b");

    // [CallerFilePath] is a path on the machine that COMPILED the tests. CI compiles once and runs the shards on other
    // machines, so a test that read the source tree through it failed wherever the checkout has another folder.
    [Fact]
    public void R11_SourceFiles_AreNeverFoundByACompiledPath()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            if (file.RelPath == TestRootRelPath + "/Helpers/PerfBudget.cs") continue; // takes the file's name from it, never opens it
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in CompiledPath.Matches(file.Skeleton))
            {
                var owner = corpus.OwnerOf(file, m.Index);
                AddOnce(seen, violations, "R11", file, m.Index, $"class {owner?.Name ?? "<top-level>"}",
                    "uses [CallerFilePath] — a path on the machine that compiled the tests");
            }
        }

        AssertClean("R11", violations,
            "Find source files from Helpers/SourceTree.Root, never through [CallerFilePath]: CI compiles the tests once and " +
            "runs them on machines whose checkout is in another folder.");
    }

    // The signals whose default action dumps core (signal(7)), by name, and by number on Linux.
    private const string CoreDumpSignal = @"(?:(?:SIG)?(?:QUIT|ILL|TRAP|ABRT|IOT|BUS|FPE|SEGV|XCPU|XFSZ|SYS)|3|4|5|6|7|8|11|24|25|31)\b";

    // In a shell script (`kill -SEGV $$`, `pkill -s 11`), as an argument of the kill program, through UnixSignal.Send.
    private static readonly Regex SendsCoreDumpSignal = new(
        @"\b(?:kill|pkill|killall)\s+-(?:-signal[\s=]|[sn]\s+)?" + CoreDumpSignal +
        @"|""kill""[^;]*?""-" + CoreDumpSignal + @"""" +
        @"|""-(?:SIG)?(?:QUIT|ILL|TRAP|ABRT|IOT|BUS|FPE|SEGV|XCPU|XFSZ|SYS)""" +
        @"|\bUnixSignal\s*\.\s*Send\s*\([^;]*?,\s*(?:[\w.]+\.)?" + CoreDumpSignal + @"\s*\)",
        RegexOptions.IgnoreCase);

    [Theory]
    [InlineData("""["-c", "echo ready; kill -SEGV $$"]""", true)]
    [InlineData("""["-c", "kill -s SIGABRT $$"]""", true)]
    [InlineData("""["-c", "kill -11 $$"]""", true)]
    [InlineData("""["-c", "pkill -QUIT -f x"]""", true)]
    [InlineData("""new ProcessStartInfo(Program("kill"), ["-6", pid])""", true)]
    [InlineData("""[InlineData("--daemon", "-QUIT")]""", true)]
    [InlineData("UnixSignal.Send(pid, 3)", true)]
    [InlineData("UnixSignal.Send(server.Id, UnixSignal.SIGQUIT)", true)]
    [InlineData("""["-c", "kill -KILL $$"]""", false)]
    [InlineData("""["-c", "kill -9 $PPID; kill -0 $P; kill -TSTP $$"]""", false)]
    [InlineData("""["-c", "pkill -f sys"]""", false)]
    [InlineData("""new ProcessStartInfo(Program("kill"), ["-TERM", pid])""", false)]
    [InlineData("UnixSignal.Send(pid, 2)", false)]
    [InlineData("""["-c", "exit 139"]""", false)]
    public void R12_ThePattern_MatchesOnlySignalsThatDumpCore(string code, bool hit) =>
        Assert.Equal(hit, SendsCoreDumpSignal.IsMatch(code));

    // A program crashed on purpose leaves a core dump and a crash alarm on the machine that runs the tests. Two tests
    // did it with `kill -SEGV $$` (ProcessExitCodeTests' forerunner, then JobEndingsTests), and the alarm they kept
    // raising for dash would have hidden a real crash.
    [Fact]
    public void R12_Tests_NeverSendASignalThatDumpsCore()
    {
        var corpus = Corpus.Instance;
        var violations = new List<Violation>();
        foreach (var file in corpus.Files)
        {
            if (file.RelPath == TestRootRelPath + "/Hygiene/TestHygieneInvariantTests.cs") continue; // the samples above
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in SendsCoreDumpSignal.Matches(file.Code))
            {
                var owner = corpus.OwnerOf(file, m.Index);
                AddOnce(seen, violations, "R12", file, m.Index, $"class {owner?.Name ?? "<top-level>"}",
                    $"`{Collapse(m.Value)}` — a signal that dumps core");
            }
        }

        AssertClean("R12", violations,
            "End the program with `kill -KILL $$` (an ending by a signal, no dump), or with `exit 139` where only the code of " +
            "a crash matters. Check how a dumped core is decoded by its literal wait status (0x8b), as " +
            "ProcessExitCodeTests.AWaitStatus_IsReportedAsAShellWould_WithOrWithoutACoreDump does (#1180). Why: each run " +
            "leaves a core dump and a crash alarm on the machine, and those hide a real crash.");
    }

    // ------------------------------------------------------------------ reporting

    private sealed record Violation(string Rule, SourceFile File, int Offset, string KeyText, string Message)
    {
        public string Key => $"{Rule}::{File.RelPath}::{KeyText}";
        public int Line => File.LineOf(Offset);
    }

    private static void AddOnce(HashSet<string> seen, List<Violation> list, string rule, SourceFile file,
        int offset, string keyText, string message)
    {
        if (seen.Add(file.RelPath + "::" + keyText))
            list.Add(new Violation(rule, file, offset, keyText, message));
    }

    private static void AssertClean(string rule, List<Violation> violations, string remedy)
    {
        var allowlist = Allowlist.Instance;
        var current = violations.Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        var fresh = violations.Where(v => !allowlist.Keys.ContainsKey(v.Key))
            .GroupBy(v => v.Key).Select(g => g.First())
            .OrderBy(v => v.Key, StringComparer.Ordinal).ToList();
        var stale = allowlist.Keys.Keys
            .Where(k => k.StartsWith(rule + "::", StringComparison.Ordinal) && !current.Contains(k))
            .OrderBy(k => k, StringComparer.Ordinal).ToList();
        var malformed = allowlist.Malformed.Where(l => l.StartsWith(rule + "::", StringComparison.Ordinal)).ToList();

        if (fresh.Count == 0 && stale.Count == 0 && malformed.Count == 0) return;

        var sb = new StringBuilder();
        if (fresh.Count > 0)
        {
            sb.AppendLine($"{rule}: {fresh.Count} violation(s) not in {AllowlistRelPath}.");
            sb.AppendLine(remedy);
            foreach (var v in fresh)
                sb.AppendLine($"  {v.File.RelPath}:{v.Line}: {v.Message}");
            sb.AppendLine();
            sb.AppendLine("Fix the code (preferred). Only if it is genuinely safe today, paste into the allowlist with a reason:");
            foreach (var v in fresh)
                sb.AppendLine($"{v.Key}  # debt: <why it is safe today>");
        }
        if (stale.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"{rule}: {stale.Count} allowlist entr(y/ies) no longer match anything — delete them " +
                          "(the list only shrinks):");
            foreach (var k in stale) sb.AppendLine(k);
        }
        if (malformed.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"{rule}: allowlist entries without a `  # rationale`:");
            foreach (var l in malformed) sb.AppendLine(l);
        }
        Assert.Fail(sb.ToString());
    }

    private static string Collapse(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    // ------------------------------------------------------------------ allowlist

    private sealed class Allowlist
    {
        public static Allowlist Instance => Lazy.Value;
        private static readonly Lazy<Allowlist> Lazy = new(() => new Allowlist());

        /// <summary>key → rationale.</summary>
        public Dictionary<string, string> Keys { get; } = new(StringComparer.Ordinal);
        public List<string> Malformed { get; } = new();

        private Allowlist()
        {
            var path = Path.Combine(Corpus.RepoRoot, AllowlistRelPath);
            if (!File.Exists(path)) return;
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.TrimEnd();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var sep = line.IndexOf("  #", StringComparison.Ordinal);
                if (sep < 0 || line[(sep + 3)..].Trim().Length == 0)
                {
                    Malformed.Add(line);
                    continue;
                }
                Keys[line[..sep]] = line[(sep + 3)..].Trim();
            }
        }
    }

    // ------------------------------------------------------------------ source model

    private readonly record struct Span(int Open, int Close);
    private readonly record struct Statement(int Start, int End);

    private sealed class SourceFile
    {
        public required string RelPath { get; init; }
        /// <summary>Comments blanked, string literals kept. Same length as the raw text.</summary>
        public required string Code { get; init; }
        /// <summary>Comments AND string/char literal contents blanked. Same length as <see cref="Code"/>.</summary>
        public required string Skeleton { get; init; }
        public List<Span> ModuleInitializerSpans { get; } = new();
        public List<Statement> Statements { get; } = new();
        private int[]? _lineStarts;

        public int LineOf(int offset)
        {
            _lineStarts ??= Code.Select((c, i) => (c, i)).Where(t => t.c == '\n').Select(t => t.i + 1).Prepend(0).ToArray();
            var idx = Array.BinarySearch(_lineStarts, offset);
            return (idx >= 0 ? idx : ~idx - 1) + 1;
        }

        /// <summary>The allowlist key text for a statement: comments stripped, whitespace collapsed, capped.</summary>
        public string KeyText(Statement st)
        {
            var text = Collapse(Code.Substring(st.Start, st.End - st.Start));
            return text.Length <= 160 ? text : text[..160];
        }
    }

    private sealed class ClassInfo
    {
        public required SourceFile File { get; init; }
        public required string Name { get; init; }
        public required int DeclStart { get; init; }
        public required Span Body { get; init; }
        public required string? CollectionArg { get; init; }
        public string? CollectionName { get; set; }
        public required bool HasTests { get; init; }
        public Dictionary<string, string> Consts { get; } = new(StringComparer.Ordinal);
        public ClassInfo? Parent { get; set; }
        public bool IsTestClass => HasTests;
        public ClassInfo? EnclosingTestClass
        {
            get
            {
                for (var p = Parent; p is not null; p = p.Parent)
                    if (p.IsTestClass) return p;
                return null;
            }
        }
    }

    private sealed class Corpus
    {
        public static Corpus Instance => Lazy.Value;
        private static readonly Lazy<Corpus> Lazy = new(() => new Corpus());
        public static string RepoRoot { get; } = FindRepoRoot();

        public List<SourceFile> Files { get; } = new();
        public List<ClassInfo> Classes { get; } = new();
        /// <summary>collection name → DisableParallelization.</summary>
        public Dictionary<string, bool> Definitions { get; } = new(StringComparer.Ordinal);

        private static readonly Regex ClassDecl = new(@"\b(?:class|record|struct|interface)\s+(?<name>[A-Za-z_]\w*)");
        private static readonly Regex CollectionAttr = new(
            @"\[\s*(?:Xunit\s*\.\s*)?(?<kind>CollectionDefinition|Collection)\s*\((?<args>(?:[^()]|\([^()]*\))*)\)");
        private static readonly Regex ConstString = new(@"\bconst\s+string\s+(?<name>\w+)\s*=\s*""(?<value>[^""]*)""");
        private static readonly Regex TestAttr = new(@"\[\s*(?:Xunit\s*\.\s*)?(?:Fact|Theory|SkippableFact|SkippableTheory)\b");
        private static readonly Regex ModuleInit = new(@"\[\s*(?:System\s*\.\s*Runtime\s*\.\s*CompilerServices\s*\.\s*)?ModuleInitializer\s*\]");
        private static readonly HashSet<string> NotNames = new(StringComparer.Ordinal) { "where", "new", "class", "struct", "record", "interface" };

        private Corpus()
        {
            var root = Path.Combine(RepoRoot, TestRootRelPath.Replace('/', Path.DirectorySeparatorChar));
            foreach (var path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(RepoRoot, path).Replace('\\', '/');
                if (rel.Contains("/obj/", StringComparison.Ordinal) || rel.Contains("/bin/", StringComparison.Ordinal))
                    continue;
                var stripped = SourceStrippers.CSharp(File.ReadAllText(path));
                var file = new SourceFile { RelPath = rel, Code = stripped.Code, Skeleton = stripped.Skeleton };
                Files.Add(file);
                ParseFile(file);
            }

            // Resolve names once every const is known.
            foreach (var cls in Classes)
            {
                var attrs = AttributeBlock(cls.File, cls.DeclStart);
                foreach (Match m in CollectionAttr.Matches(attrs))
                {
                    if (m.Groups["kind"].Value != "CollectionDefinition") continue;
                    var args = m.Groups["args"].Value;
                    var first = SplitFirstArg(args);
                    var name = ResolveName(first, cls);
                    if (name is null) continue;
                    var serial = Regex.IsMatch(args, @"\bDisableParallelization\s*=\s*true\b");
                    Definitions[name] = Definitions.TryGetValue(name, out var prior) ? prior || serial : serial;
                }
                if (cls.CollectionArg is not null)
                    cls.CollectionName = ResolveName(cls.CollectionArg, cls);
            }
        }

        private void ParseFile(SourceFile file)
        {
            var sk = file.Skeleton;

            // Classes (and records/structs, so nesting is right) with their brace spans.
            var fileClasses = new List<ClassInfo>();
            foreach (Match m in ClassDecl.Matches(sk))
            {
                var name = m.Groups["name"].Value;
                if (NotNames.Contains(name)) continue;
                var open = FindBodyOpen(sk, m.Index + m.Length);
                if (open < 0) continue;
                var close = MatchBrace(sk, open);
                if (close < 0) continue;

                var attrs = AttributeBlock(file, m.Index);
                string? collectionArg = null;
                foreach (Match a in CollectionAttr.Matches(attrs))
                    if (a.Groups["kind"].Value == "Collection")
                        collectionArg = SplitFirstArg(a.Groups["args"].Value);

                var cls = new ClassInfo
                {
                    File = file, Name = name, DeclStart = m.Index, Body = new Span(open, close),
                    CollectionArg = collectionArg,
                    HasTests = TestAttr.IsMatch(sk.AsSpan(open, close - open).ToString()),
                };
                foreach (Match c in ConstString.Matches(file.Code.Substring(open, close - open)))
                    cls.Consts.TryAdd(c.Groups["name"].Value, c.Groups["value"].Value);
                fileClasses.Add(cls);
            }
            foreach (var cls in fileClasses)
                cls.Parent = fileClasses
                    .Where(o => o != cls && o.Body.Open < cls.DeclStart && o.Body.Close > cls.Body.Close)
                    .OrderByDescending(o => o.Body.Open).FirstOrDefault();
            Classes.AddRange(fileClasses);

            foreach (Match m in ModuleInit.Matches(sk))
            {
                var open = sk.IndexOf('{', m.Index);
                if (open < 0) continue;
                var close = MatchBrace(sk, open);
                if (close > 0) file.ModuleInitializerSpans.Add(new Span(open, close));
            }

            // Statements: text between a `;`/`{`/`}` boundary and the next `;`.
            var start = 0;
            for (var i = 0; i < sk.Length; i++)
            {
                var ch = sk[i];
                if (ch == '{' || ch == '}') { start = i + 1; continue; }
                if (ch != ';') continue;
                var s = start;
                while (s < i && char.IsWhiteSpace(sk[s])) s++;
                if (s < i) file.Statements.Add(new Statement(s, i));
                start = i + 1;
            }
        }

        /// <summary>The attribute/modifier text preceding a declaration, back to the previous `;`, `{` or `}`.</summary>
        private static string AttributeBlock(SourceFile file, int declStart)
        {
            var i = declStart - 1;
            while (i >= 0 && file.Skeleton[i] is not (';' or '{' or '}')) i--;
            return file.Code.Substring(i + 1, declStart - i - 1);
        }

        private static int FindBodyOpen(string sk, int from)
        {
            for (var i = from; i < sk.Length; i++)
            {
                if (sk[i] == '{') return i;
                if (sk[i] == ';') return -1; // `record R(int A);` — no body
            }
            return -1;
        }

        private static int MatchBrace(string sk, int open)
        {
            var depth = 0;
            for (var i = open; i < sk.Length; i++)
            {
                if (sk[i] == '{') depth++;
                else if (sk[i] == '}' && --depth == 0) return i;
            }
            return -1;
        }

        private static string SplitFirstArg(string args)
        {
            var depth = 0;
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] == '(') depth++;
                else if (args[i] == ')') depth--;
                else if (args[i] == ',' && depth == 0) return args[..i].Trim();
            }
            return args.Trim();
        }

        private string? ResolveName(string arg, ClassInfo context)
        {
            var lit = Regex.Match(arg, @"^""(?<v>[^""]*)""$");
            if (lit.Success) return lit.Groups["v"].Value;
            var nameOf = Regex.Match(arg, @"^nameof\s*\(\s*(?:[\w.]+\.)?(?<v>\w+)\s*\)$");
            if (nameOf.Success) return nameOf.Groups["v"].Value;
            var qualified = Regex.Match(arg, @"^(?:[\w.]+\.)?(?<type>\w+)\s*\.\s*(?<member>\w+)$");
            if (qualified.Success)
            {
                foreach (var c in Classes.Where(c => c.Name == qualified.Groups["type"].Value))
                    if (c.Consts.TryGetValue(qualified.Groups["member"].Value, out var v)) return v;
                return null;
            }
            if (Regex.IsMatch(arg, @"^\w+$"))
            {
                for (var c = context; c is not null; c = c.Parent)
                    if (c.Consts.TryGetValue(arg, out var v)) return v;
                foreach (var c in Classes.Where(c => c.File == context.File))
                    if (c.Consts.TryGetValue(arg, out var v)) return v;
            }
            return null;
        }

        /// <summary>Innermost class whose body contains <paramref name="offset"/>.</summary>
        public ClassInfo? OwnerOf(SourceFile file, int offset) =>
            Classes.Where(c => c.File == file && c.Body.Open < offset && c.Body.Close > offset)
                .OrderByDescending(c => c.Body.Open).FirstOrDefault();

        /// <summary>A class counts as serial if it, or a class enclosing it, is in a DisableParallelization collection.</summary>
        public bool IsSerial(ClassInfo cls)
        {
            for (var c = cls; c is not null; c = c.Parent)
                if (c.CollectionName is { } n && Definitions.TryGetValue(n, out var serial))
                    return serial;
            return false;
        }

        public string DescribeCollection(ClassInfo cls)
        {
            if (cls.CollectionName is null) return " (no [Collection])";
            return Definitions.TryGetValue(cls.CollectionName, out var serial)
                ? serial ? "" : $" ([Collection(\"{cls.CollectionName}\")] is defined without DisableParallelization)"
                : $" ([Collection(\"{cls.CollectionName}\")] has no [CollectionDefinition] — implicit, still parallel)";
        }

        /// <summary>Test classes that reference a helper by name (outside the helper's own body).</summary>
        public IEnumerable<ClassInfo> UsersOf(ClassInfo helper)
        {
            var word = new Regex($@"\b{Regex.Escape(helper.Name)}\b");
            foreach (var cls in Classes)
            {
                if (!cls.IsTestClass || cls == helper) continue;
                var body = cls.File.Skeleton.Substring(cls.Body.Open, cls.Body.Close - cls.Body.Open);
                if (word.IsMatch(body)) yield return cls;
            }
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
}
