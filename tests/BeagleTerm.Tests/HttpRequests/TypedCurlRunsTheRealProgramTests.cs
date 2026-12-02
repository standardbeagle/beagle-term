using System.Text.RegularExpressions;
using BeagleTerm.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary>
/// A <c>curl</c> or <c>wget</c> the user types runs the real program, in every mode, exactly as it did
/// before the HTTP client existed. The client is reached only on purpose (<c>beaglectl http</c>, the MCP
/// <c>http_request</c> tool, the panel itself), never by rewriting, routing or shadowing a typed line.
///
/// <para>
/// Two halves. The bash-mode path of <c>sm.exec</c> is <c>sm.TranspileBash(command) ?? command</c>:
/// what the transpiler makes of a curl/wget line is what runs, so these lines must come back from it
/// either untouched (null: run as typed) or as an invocation of the same program with the same
/// arguments. And nothing outside the HTTP capability may know the importer or the runner exists, so
/// no execution path (<c>sm.exec</c>, PTY routing, <c>beaglectl exec</c>, the transpiler) can divert
/// a typed line into one. <c>TypedCurlRealProgramIntegrationTests</c> proves the end-to-end half.
/// </para>
/// </summary>
public sealed class TypedCurlRunsTheRealProgramTests
{
    [Theory]
    [InlineData("curl -s https://example.test/a", "curl")]
    [InlineData("curl -X POST -H 'A: b' -d '{}' https://example.test/a", "curl")]
    [InlineData("curl -sSL -k --compressed https://example.test/a", "curl")]
    [InlineData("wget -qO- https://example.test/a", "wget")]
    [InlineData("wget --header='A: b' https://example.test/a", "wget")]
    public void BashModeLine_IsTheProgramItself(string line, string program)
    {
        var transpiled = PowerShellHost.TranspileBashStatic(line);
        if (transpiled is null) return; // runs exactly as typed

        // Still the program, still the URL; never an HTTP cmdlet or the panel's object.
        Assert.Matches(new Regex($@"(^|[\s&'""]){program}(\.exe)?(['""]|\s|$)"), transpiled);
        Assert.Contains("https://example.test/a", transpiled);
        foreach (var diverted in new[] { "Invoke-WebRequest", "Invoke-RestMethod", "Invoke-Api", "httpRequest", "http." })
            Assert.DoesNotContain(diverted, transpiled, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The importer (<c>HttpCommandLine</c>) and the sender (<c>HttpRequestRunner</c>) are known only to
    /// the HTTP capability and to the composition that builds it. The interception this replaced was a
    /// call from <c>SmRpcHandler</c>; this fails if any such call comes back, wherever it is added.
    /// </summary>
    [Fact]
    public void OnlyTheHttpCapability_KnowsTheImporterAndTheRunner()
    {
        var root = FindRepoRoot();
        var allowed = new[]
        {
            Path.Combine("src", "BeagleTerm.SessionServer", "Capabilities", "Http") + Path.DirectorySeparatorChar,
            Path.Combine("src", "BeagleTerm.SessionServer", "Capabilities", "CapabilityComposition.cs"),
        };
        var names = new Regex(@"\b(HttpCommandLine|HttpRequestRunner|CurlFormatter)\b");
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file);
            if (rel.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                rel.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
            if (allowed.Any(a => rel.StartsWith(a, StringComparison.Ordinal))) continue;
            var code = Regex.Replace(File.ReadAllText(file), @"/\*.*?\*/", "", RegexOptions.Singleline);
            code = Regex.Replace(code, @"//.*$", "", RegexOptions.Multiline);
            if (names.IsMatch(code)) violations.Add(rel);
        }
        Assert.True(violations.Count == 0, "Outside the HTTP capability: " + string.Join(", ", violations));
    }

    [Fact]
    public void SmExec_HasNoHttpPath()
    {
        var code = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "BeagleTerm.SessionServer", "SmRpcHandler.cs"));
        Assert.DoesNotContain("Capabilities.Http", code, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpRequestSpec", code, StringComparison.Ordinal);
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
