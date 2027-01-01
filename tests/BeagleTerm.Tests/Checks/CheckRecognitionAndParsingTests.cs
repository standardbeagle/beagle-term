using System.Text;
using BeagleTerm.SessionServer.Checks;
using Xunit;

namespace BeagleTerm.Tests.Checks;

/// <summary>
/// The daemon's check recognition (docs/features/checks.md): which commands are builds, tests and lints,
/// and what each tool's real output says — counts, file:line diagnostics, failed tests by name.
/// </summary>
public class CheckRecognitionTests
{
    [Theory]
    [InlineData("dotnet", "build", "build", "dotnet")]
    [InlineData("dotnet", "test --no-build", "test", "dotnet")]
    [InlineData("dotnet", "format --verify-no-changes", "lint", "dotnet-format")]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe", "build", "build", "dotnet")]
    [InlineData("tman", "gate", "test", "tman")]
    [InlineData("tman", "build", "build", "tman")]
    [InlineData("tman", "vitest", "test", "vitest")]
    [InlineData("tman", "check", "lint", "svelte-check")]
    [InlineData("cargo", "build --release", "build", "cargo")]
    [InlineData("cargo", "test", "test", "cargo")]
    [InlineData("cargo", "clippy", "lint", "clippy")]
    [InlineData("go", "test ./...", "test", "go")]
    [InlineData("go", "build ./...", "build", "go")]
    [InlineData("go", "vet ./...", "lint", "go-vet")]
    [InlineData("pnpm", "test", "test", "pnpm test")]
    [InlineData("npm", "run lint", "lint", "npm lint")]
    [InlineData("yarn", "build", "build", "yarn build")]
    [InlineData("pnpm", "run test:unit", "test", "pnpm test:unit")]
    [InlineData("pnpm", "exec vitest run", "test", "vitest")]
    [InlineData("npx", "vitest run", "test", "vitest")]
    [InlineData("npx", "tsc --noEmit", "build", "tsc")]
    [InlineData("./node_modules/.bin/eslint", ".", "lint", "eslint")]
    [InlineData("svelte-check", "", "lint", "svelte-check")]
    [InlineData("pytest", "-q", "test", "pytest")]
    [InlineData("python3", "-m pytest tests", "test", "pytest")]
    [InlineData("uv", "run pytest", "test", "pytest")]
    [InlineData("ruff", "check .", "lint", "ruff")]
    [InlineData("mypy", "src", "lint", "mypy")]
    [InlineData("make", "", "build", "make")]
    [InlineData("make", "test", "test", "make")]
    [InlineData("env", "CI=1 dotnet test", "test", "dotnet")]
    public void Recognizes(string program, string args, string kind, string tool)
    {
        var argv = args.Length == 0 ? [] : args.Split(' ');
        var r = CheckRecognizer.Recognize(program, argv);
        Assert.NotNull(r);
        Assert.Equal(kind, r!.Kind);
        Assert.Equal(tool, r.Tool);
    }

    [Theory]
    [InlineData("dotnet", "run")]
    [InlineData("dotnet", "watch")]
    [InlineData("go", "run .")]
    [InlineData("cargo", "run")]
    [InlineData("pnpm", "dev")]
    [InlineData("npm", "install")]
    [InlineData("vim", "build.cs")]
    [InlineData("pwsh", "-NoLogo")]
    [InlineData("claude", "")]
    [InlineData("ls", "-la")]
    public void LeavesOtherCommandsAlone(string program, string args)
        => Assert.Null(CheckRecognizer.Recognize(program, args.Length == 0 ? [] : args.Split(' ')));

    [Fact]
    public void AWholeLineIsSplit_LikeAnAdoptedCommandTerminal()
    {
        Assert.Equal("test", CheckRecognizer.Recognize("CI=1 pnpm run \"test\"", null)!.Kind);
        Assert.Equal("dotnet", CheckRecognizer.RecognizeLine("dotnet build App.sln | tee log")!.Tool);
        Assert.Null(CheckRecognizer.RecognizeLine("   "));
    }
}

public class CheckLineAssemblerTests
{
    private static List<string> Lines(params string[] chunks)
    {
        var lines = new List<string>();
        var a = new CheckLineAssembler(lines.Add);
        foreach (var c in chunks) a.Feed(Encoding.UTF8.GetBytes(c));
        a.Flush();
        return lines;
    }

    [Fact]
    public void StripsColorAndJoinsLinesSplitAcrossChunks()
        => Assert.Equal(["src/a.ts(1,2): error TS1: bad", "next"],
            Lines("\u001b[31msrc/a.ts(1,2): err", "or TS1: bad\u001b[0m\r\n", "next"));

    [Fact]
    public void ACarriageReturnRedrawReplacesTheLine()
        => Assert.Equal(["Tests 3 passed (3)"], Lines("running 1/3\rrunning 2/3\rTests 3 passed (3)\n"));

    [Fact]
    public void OscTitlesAreNotText()
        => Assert.Equal(["hello"], Lines("\u001b]0;my title\u0007hello\n"));

    [Fact]
    public void AMultiByteCharacterSplitBetweenChunksSurvives()
    {
        var bytes = Encoding.UTF8.GetBytes("✖ 2 problems\n");
        var lines = new List<string>();
        var a = new CheckLineAssembler(lines.Add);
        a.Feed(bytes.AsSpan(0, 1));
        a.Feed(bytes.AsSpan(1));
        Assert.Equal(["✖ 2 problems"], lines);
    }

    [Fact]
    public void AConPtyCursorMoveToAnotherRowEndsTheLine()
        => Assert.Equal(["Build FAILED.", @"C:\w\Program.cs(3,1): error CS1002: ; expected"],
            Lines("\u001b[5;1HBuild FAILED.\u001b[6;1H" + @"C:\w\Program.cs(3,1): error CS1002: ; expected" + "\r\n"));

    // ConPTY writes a run of blanks as a cursor move, not spaces: "error", one blank, "here" on row 7
    // is either CUP to column 7 or CUF 1, and text that starts at column 3 is measured from there.
    [Fact]
    public void ASameRowJumpPastTheTextStandsForBlanks()
        => Assert.Equal(["error here", "error here", "error   here"],
            Lines("\u001b[7;1Herror\u001b[7;7Hhere\r\n",
                  "error\u001b[1Chere\n",
                  "\u001b[9;3Herror\u001b[9;11Hhere\n"));

    [Fact]
    public void AnAdjacentSameRowMoveAddsNothing()
        => Assert.Equal(["errorhere"], Lines("\u001b[7;1Herror\u001b[7;6Hhere\n"));

    [Fact]
    public void AnEndlessLineIsBounded()
    {
        var lines = Lines(new string('x', CheckLineAssembler.MaxLineChars * 3) + "\n");
        Assert.All(lines, l => Assert.True(l.Length <= CheckLineAssembler.MaxLineChars));
    }
}

public class CheckOutputParserTests
{
    [Fact]
    public void APattern_IsBuiltAtItsFirstMatch_NotBefore()
    {
        var pattern = new CheckOutputParser.Pattern(@"^error (?<n>\d+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.False(pattern.Built);
        Assert.Equal("7", pattern.Match("ERROR 7").Groups["n"].Value);
        Assert.True(pattern.Built);
        Assert.False(pattern.IsMatch("errors 7"));
    }

    private static CheckOutputParser Parse(CheckParserFamilies families, string output)
    {
        var p = new CheckOutputParser(families);
        foreach (var line in output.Replace("\r\n", "\n").Split('\n')) p.Line(line);
        p.Finish();
        return p;
    }

    [Fact]
    public void DotnetBuild()
    {
        var p = Parse(CheckParserFamilies.Dotnet, """
              Determining projects to restore...
            /src/App/Program.cs(3,9): error CS1002: ; expected [/src/App/App.csproj]
            /src/App/Util.cs(10,5): warning CS0168: The variable 'e' is declared but never used [/src/App/App.csproj]
            /src/App/Program.cs(3,9): error CS1002: ; expected [/src/App/App.csproj]
            MSBUILD : error MSB1009: Project file does not exist.

            Build FAILED.
                1 Warning(s)
                2 Error(s)
            """);
        Assert.Equal(2, p.Counts.Errors);
        Assert.Equal(1, p.Counts.Warnings);
        var first = p.Diagnostics[0];
        Assert.Equal(("/src/App/Program.cs", 3, 9, "error", "CS1002", "; expected"), (first.File, first.Line, first.Col, first.Severity, first.Code, first.Message));
        Assert.Equal(3, p.Diagnostics.Count); // the repeated line is one diagnostic
        Assert.Null(p.Diagnostics[2].File);   // MSBUILD is a tool, not a file
    }

    [Fact]
    public void DotnetTerminalLoggerSummary()
    {
        var p = Parse(CheckParserFamilies.Dotnet, "Build failed with 3 error(s) and 1 warning(s) in 2.1s");
        Assert.Equal((3, 1), (p.Counts.Errors, p.Counts.Warnings));
    }

    [Fact]
    public void DotnetTest()
    {
        var p = Parse(CheckParserFamilies.Dotnet, """
              Failed App.Tests.MathTests.Adds [3 ms]
              Error Message:
               Assert.Equal() Failure
            Failed!  - Failed:     1, Passed:    10, Skipped:     2, Total:    13, Duration: 2 s - App.Tests.dll (net10.0)
            """);
        Assert.Equal((10, 1, 2), (p.Counts.Passed, p.Counts.Failed, p.Counts.Skipped));
        Assert.Equal("App.Tests.MathTests.Adds", Assert.Single(p.FailedTests).Name);
    }

    [Fact]
    public void Vitest()
    {
        var p = Parse(CheckParserFamilies.Js, """
             FAIL  src/math.test.ts > math > adds
            AssertionError: expected 3 to be 4
             Test Files  1 failed | 4 passed (5)
                  Tests  1 failed | 20 passed | 2 skipped (23)
            """);
        Assert.Equal((20, 1, 2), (p.Counts.Passed, p.Counts.Failed, p.Counts.Skipped));
        var t = Assert.Single(p.FailedTests);
        Assert.Equal("src/math.test.ts > math > adds", t.Name);
        Assert.Equal("src/math.test.ts", t.File);
    }

    [Fact]
    public void Jest()
    {
        var p = Parse(CheckParserFamilies.Js, """
              ● Calculator › divides by zero

            Tests:       1 failed, 7 passed, 8 total
            """);
        Assert.Equal((7, 1), (p.Counts.Passed, p.Counts.Failed));
        Assert.Equal("Calculator › divides by zero", Assert.Single(p.FailedTests).Name);
    }

    [Fact]
    public void TscBothStyles()
    {
        var p = Parse(CheckParserFamilies.Js, """
            src/a.ts(3,7): error TS2322: Type 'string' is not assignable to type 'number'.
            src/b.ts:12:1 - error TS2304: Cannot find name 'foo'.

            Found 2 errors in 2 files.
            """);
        Assert.Equal(2, p.Counts.Errors);
        Assert.Equal(["src/a.ts:3:TS2322", "src/b.ts:12:TS2304"], p.Diagnostics.Select(d => $"{d.File}:{d.Line}:{d.Code}"));
    }

    [Fact]
    public void Eslint()
    {
        var p = Parse(CheckParserFamilies.Js, """
            /repo/src/app.js
              3:10  error    'x' is defined but never used  no-unused-vars
              7:1   warning  Unexpected console statement   no-console

            ✖ 2 problems (1 error, 1 warning)
            """);
        Assert.Equal((1, 1), (p.Counts.Errors, p.Counts.Warnings));
        var d = p.Diagnostics[0];
        Assert.Equal(("/repo/src/app.js", 3, 10, "no-unused-vars"), (d.File, d.Line, d.Col, d.Code));
        Assert.Equal("warning", p.Diagnostics[1].Severity);
    }

    [Fact]
    public void SvelteCheck()
    {
        var p = Parse(CheckParserFamilies.Js, """
            /repo/src/App.svelte:4:5
            Error: Cannot find name 'count'. (ts)
            1690000000 WARNING "src/B.svelte" 2:1 "A11y: img element should have an alt attribute"
            svelte-check found 1 error and 1 warning in 2 files
            """);
        Assert.Equal((1, 1), (p.Counts.Errors, p.Counts.Warnings));
        Assert.Equal(("/repo/src/App.svelte", 4, "error"), (p.Diagnostics[0].File, p.Diagnostics[0].Line, p.Diagnostics[0].Severity));
        Assert.Equal("src/B.svelte", p.Diagnostics[1].File);
    }

    [Fact]
    public void Cargo()
    {
        var p = Parse(CheckParserFamilies.Cargo, """
            error[E0425]: cannot find value `x` in this scope
             --> src/main.rs:4:13
              |
            warning: unused variable: `y`
             --> src/lib.rs:2:9
            error: could not compile `app` (bin "app") due to 1 previous error
            test tests::adds ... FAILED
            test result: FAILED. 3 passed; 1 failed; 0 ignored; 0 measured; 0 filtered out
            """);
        Assert.Equal(("src/main.rs", 4, 13, "E0425"), (p.Diagnostics[0].File, p.Diagnostics[0].Line, p.Diagnostics[0].Col, p.Diagnostics[0].Code));
        Assert.Equal(2, p.Diagnostics.Count); // "could not compile" is cargo's wrap-up, not a problem in the code
        Assert.Equal((1, 1), (p.Counts.Errors, p.Counts.Warnings));
        Assert.Equal((3, 1), (p.Counts.Passed, p.Counts.Failed));
        Assert.Equal("tests::adds", Assert.Single(p.FailedTests).Name);
    }

    [Fact]
    public void GoTest()
    {
        var p = Parse(CheckParserFamilies.Go, """
            === RUN   TestAdd
                math_test.go:12: got 3, want 4
            --- FAIL: TestAdd (0.00s)
            --- PASS: TestSub (0.00s)
            --- SKIP: TestMul (0.00s)
            FAIL
            """);
        Assert.Equal((1, 1, 1), (p.Counts.Passed, p.Counts.Failed, p.Counts.Skipped));
        Assert.Equal("TestAdd", Assert.Single(p.FailedTests).Name);
        Assert.Equal(("math_test.go", 12), (p.Diagnostics[0].File, p.Diagnostics[0].Line));
    }

    [Fact]
    public void GoBuild()
    {
        var p = Parse(CheckParserFamilies.Go, "# app\n./main.go:5:2: undefined: x\n");
        var d = Assert.Single(p.Diagnostics);
        Assert.Equal(("./main.go", 5, 2, "undefined: x"), (d.File, d.Line, d.Col, d.Message));
        Assert.Equal(1, p.Counts.Errors);
    }

    [Fact]
    public void Pytest()
    {
        var p = Parse(CheckParserFamilies.Python, """
            tests/test_math.py:7: AssertionError
            FAILED tests/test_math.py::test_add - assert 3 == 4
            ========================= 1 failed, 5 passed, 1 skipped in 0.12s =========================
            """);
        Assert.Equal((5, 1, 1), (p.Counts.Passed, p.Counts.Failed, p.Counts.Skipped));
        var t = Assert.Single(p.FailedTests);
        Assert.Equal(("tests/test_math.py::test_add", "assert 3 == 4", "tests/test_math.py"), (t.Name, t.Message, t.File));
        Assert.Equal(("tests/test_math.py", 7), (p.Diagnostics[0].File, p.Diagnostics[0].Line));
    }

    /// <summary><c>pytest -q --tb=short</c>: totals without "=", and the place on a line before the error.</summary>
    [Fact]
    public void Pytest_QuietWithShortTraceback()
    {
        var p = Parse(CheckParserFamilies.Python, """
            ..F                                                                      [100%]
            =================================== FAILURES ===================================
            _________________________ test_product_without_ratings _________________________
            test_ratings.py:13: in test_product_without_ratings
                assert average([]) == 0
            ratings.py:4: in average
                return round(total / len(ratings), 1)
            E   ZeroDivisionError: division by zero
            E   and a second line of the same error
            =========================== short test summary info ============================
            FAILED test_ratings.py::test_product_without_ratings - ZeroDivisionError: division by zero
            1 failed, 2 passed in 0.02s
            """);
        Assert.Equal((2, 1, 0), (p.Counts.Passed, p.Counts.Failed, p.Counts.Errors));
        var d = Assert.Single(p.Diagnostics);
        Assert.Equal(("ratings.py", 4, "ZeroDivisionError: division by zero"), (d.File, d.Line, d.Message));
        Assert.Single(p.FailedTests);
    }

    [Fact]
    public void Pytest_QuietAndPassing_IsCounted()
        => Assert.Equal(3, Parse(CheckParserFamilies.Python, "3 passed in 0.01s").Counts.Passed);

    [Fact]
    public void Diagnostics_AreCapped_CountsAreNot()
    {
        var p = new CheckOutputParser(CheckParserFamilies.Dotnet);
        for (var i = 0; i < CheckLimits.MaxDiagnostics + 50; i++) p.Line($"/src/A.cs({i + 1},1): error CS0001: bad {i}");
        Assert.Equal(CheckLimits.MaxDiagnostics, p.Diagnostics.Count);
        Assert.Equal(CheckLimits.MaxDiagnostics + 50, p.Counts.Errors);
        Assert.True(p.Truncated);
    }

    [Fact]
    public void LongFieldsAreClipped()
    {
        var p = Parse(CheckParserFamilies.Dotnet, $"/src/A.cs(1,1): error CS0001: {new string('m', 5000)}");
        Assert.True(p.Diagnostics[0].Message.Length <= CheckLimits.MaxMessageChars + 1);
    }
}
