using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Structural guard against the flake classes this suite has actually suffered from. Each rule is a
/// source scan of <c>tests/BeagleTerm.Tests/**/*.cs</c> (comments and string literals stripped
/// first), and each is its own <c>[Fact]</c> so a failure names the rule. See
/// <c>.claude/rules/test-hygiene.md</c> for the why.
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
            "or set the variable from a [ModuleInitializer].");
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
            "for reasons unrelated to the code. Prefer a LOWER bound plus an outcome only the mechanism under test " +
            "can produce; otherwise put the class in [Collection(\"TimingSensitive\")].");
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
            "SqliteConnection.ClearAllPools() can dispose a handle another test is opening. Open the test's own " +
            "connections with Pooling=False (closing them then releases the file), or clear only your own pool " +
            "with SqliteConnection.ClearPool(conn); otherwise put the class in a DisableParallelization collection.");
    }

    private static readonly Regex RealStateConstructor = new(
        @"\bnew\s+(?:[A-Za-z_][\w]*\s*\.\s*)*(?<type>SessionServer|SessionStore|SessionRegistry)\s*\(\s*\)");

    // The parameterless constructors of these three open the developer's REAL state: SessionStore()
    // ~/.config/beagleterm/sessions.db, SessionRegistry() sessions.kdl, and the production daemon
    // SessionServer() its desktops.db (migrated on open), registry and transcripts. A test run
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
            "Never construct SessionStore(), SessionRegistry() or SessionServer() with no arguments in a test: each opens " +
            "(and the stores migrate) the developer's real files. Use TempStore.Create() / a temp path overload, or " +
            "BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests() for an in-process remote-mode daemon.");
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
                var (code, skeleton) = CSharpStripper.Strip(File.ReadAllText(path));
                var file = new SourceFile { RelPath = rel, Code = code, Skeleton = skeleton };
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

    /// <summary>
    /// Produces two same-length views of a C# file: comments blanked (strings kept, for attribute
    /// arguments and allowlist keys), and comments plus string/char literal contents blanked (for
    /// matching code and counting braces — a `{` in a string must not open a scope). Newlines are
    /// preserved so offsets map to lines. Handles regular, verbatim, interpolated (with nested
    /// holes) and raw string literals — enough for a lint, and erring toward keeping code visible.
    /// </summary>
    private static class CSharpStripper
    {
        public static (string Code, string Skeleton) Strip(string src)
        {
            var code = src.ToCharArray();
            var sk = src.ToCharArray();
            var i = 0;
            while (i < src.Length)
            {
                var c = src[i];
                if (c == '/' && i + 1 < src.Length && src[i + 1] == '/')
                {
                    var end = src.IndexOf('\n', i);
                    if (end < 0) end = src.Length;
                    Blank(code, i, end); Blank(sk, i, end);
                    i = end;
                }
                else if (c == '/' && i + 1 < src.Length && src[i + 1] == '*')
                {
                    var end = src.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    end = end < 0 ? src.Length : end + 2;
                    Blank(code, i, end); Blank(sk, i, end);
                    i = end;
                }
                else if (IsStringStart(src, i, out var prefixLen))
                {
                    var end = SkipString(src, i, prefixLen);
                    Blank(sk, i + prefixLen, end - 1 > i + prefixLen ? end - 1 : end);
                    i = end;
                }
                else if (c == '\'')
                {
                    var j = i + 1;
                    while (j < src.Length && src[j] != '\'' && src[j] != '\n')
                        j += src[j] == '\\' ? 2 : 1;
                    var end = Math.Min(j + 1, src.Length);
                    Blank(sk, i + 1, Math.Max(i + 1, end - 1));
                    i = end;
                }
                else i++;
            }
            return (new string(code), new string(sk));
        }

        private static void Blank(char[] a, int from, int to)
        {
            for (var k = from; k < to && k < a.Length; k++)
                if (a[k] != '\n' && a[k] != '\r') a[k] = ' ';
        }

        /// <summary>True at the start of a string literal; prefixLen covers `$`/`@` prefixes (not the quote).</summary>
        private static bool IsStringStart(string s, int i, out int prefixLen)
        {
            prefixLen = 0;
            var j = i;
            while (j < s.Length && (s[j] == '$' || s[j] == '@')) j++;
            if (j < s.Length && s[j] == '"' && (j == i || !(i > 0 && (char.IsLetterOrDigit(s[i - 1]) || s[i - 1] == '_'))))
            {
                prefixLen = j - i;
                return true;
            }
            return false;
        }

        /// <summary>Returns the index just past the literal starting at <paramref name="i"/>.</summary>
        private static int SkipString(string s, int i, int prefixLen)
        {
            var prefix = s.Substring(i, prefixLen);
            var interpolated = prefix.Contains('$');
            var verbatim = prefix.Contains('@');
            var q = i + prefixLen;

            // Raw string: three or more quotes, ends at the same run of quotes.
            var run = 0;
            while (q + run < s.Length && s[q + run] == '"') run++;
            if (run >= 3)
            {
                var closer = new string('"', run);
                var end = s.IndexOf(closer, q + run, StringComparison.Ordinal);
                return end < 0 ? s.Length : end + run;
            }

            var k = q + 1;
            while (k < s.Length)
            {
                var ch = s[k];
                if (!verbatim && ch == '\\') { k += 2; continue; }
                if (ch == '"')
                {
                    if (verbatim && k + 1 < s.Length && s[k + 1] == '"') { k += 2; continue; }
                    return k + 1;
                }
                if (!verbatim && ch == '\n') return k; // unterminated; don't swallow the file
                if (interpolated && ch == '{')
                {
                    if (k + 1 < s.Length && s[k + 1] == '{') { k += 2; continue; }
                    k = SkipHole(s, k + 1);
                    continue;
                }
                k++;
            }
            return s.Length;
        }

        private static int SkipHole(string s, int k)
        {
            var depth = 1;
            while (k < s.Length)
            {
                if (IsStringStart(s, k, out var p)) { k = SkipString(s, k, p); continue; }
                if (s[k] == '\'')
                {
                    k++;
                    while (k < s.Length && s[k] != '\'') k += s[k] == '\\' ? 2 : 1;
                    k++;
                    continue;
                }
                if (s[k] == '{') depth++;
                else if (s[k] == '}' && --depth == 0) return k + 1;
                k++;
            }
            return s.Length;
        }
    }
}
