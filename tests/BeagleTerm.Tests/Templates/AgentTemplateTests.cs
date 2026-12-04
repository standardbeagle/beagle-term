using System.Runtime.InteropServices;
using System.Text;
using BeagleTerm.SessionServer.Templates;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Templates;

/// <summary>
/// Agent templates: the file format, the store's bounds, and the expander every spawn path goes
/// through. Every directory here is a temp one; nothing reads the developer's own templates.
/// </summary>
public sealed class AgentTemplateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beagle-templates-" + Guid.NewGuid().ToString("N")[..8]);

    public AgentTemplateTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private AgentTemplateStore Store() => new(() => _dir);

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_dir, name), text);

    private const string Reviewer = """
        // A read-only reviewer.
        description "Read-only code review"
        command "claude" "--permission-mode" "plan" "--append-system-prompt" "{role}" "{task}"
        role "You review code.
        Do not edit files."
        cwd "~/src"
        env "REVIEW_MODE" "strict"
        name-prefix "review"
        """;

    // ---------------- parsing ----------------

    [Fact]
    public void Parse_ReadsEveryField_AndAMultiLineRole()
    {
        var t = AgentTemplateParser.Parse("reviewer", Reviewer);

        Assert.Equal("reviewer", t.Name);
        Assert.Equal("Read-only code review", t.Description);
        Assert.Equal(["claude", "--permission-mode", "plan", "--append-system-prompt", "{role}", "{task}"], t.Command);
        Assert.Equal("You review code.\nDo not edit files.", t.Role!.Replace("\r\n", "\n"));
        Assert.Equal("~/src", t.Cwd);
        Assert.Equal("strict", t.Env["REVIEW_MODE"]);
        Assert.Equal("review", t.NamePrefix);
    }

    [Fact]
    public void Parse_TheFileNameWins_AndUnknownNodesAreSkipped_BlocksIncluded()
    {
        var t = AgentTemplateParser.Parse("x", """
            name "ignored"
            future-field "a" "b"
            future-block { inner "y" }
            command "codex"
            """);

        Assert.Equal("x", t.Name);
        Assert.Equal(["codex"], t.Command);
    }

    [Theory]
    [InlineData("description \"no command\"", "'command' is required")]
    [InlineData("command \"claude\nrole \"x\"", "not valid KDL")]
    [InlineData("command \"claude\"\ncommand \"codex\"", "given twice")]
    [InlineData("command \"{task}\"", "cannot be a placeholder")]
    [InlineData("command \"claude\"\ncwd \"relative/dir\"", "'cwd' must be an absolute path")]
    [InlineData("command \"claude\"\nenv \"BEAGLE_PROCESS_ID\" \"p1\"", "cannot start with BEAGLE_")]
    [InlineData("command \"claude\"\nenv \"ONLY_NAME\"", "takes a name and a value")]
    [InlineData("command \"claude\"\nenv \"1BAD\" \"v\"", "'env' name must be")]
    [InlineData("command \"claude\"\n= what", "unexpected text")]
    [InlineData("command \"claude\"\ndescription", "needs a quoted string")]
    [InlineData("command \"claude\"\nname-prefix \"a b\"", "'name-prefix' must be")]
    public void Parse_RefusesABadFile_NamingWhy(string text, string reason)
    {
        var ex = Assert.Throws<AgentTemplateException>(() => AgentTemplateParser.Parse("t", text));
        Assert.Contains(reason, ex.Message);
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a b")]
    [InlineData("")]
    [InlineData(".hidden")]
    public void Parse_RefusesAFileNameThatIsNotATemplateName(string name)
        => Assert.Throws<AgentTemplateException>(() => AgentTemplateParser.Parse(name, "command \"x\""));

    [Fact]
    public void Parse_RefusesTooManyArguments_AndAnOverlongRole()
    {
        var many = "command " + string.Join(' ', Enumerable.Repeat("\"a\"", AgentTemplateLimits.MaxArgs + 1));
        Assert.Contains("more than", Assert.Throws<AgentTemplateException>(() => AgentTemplateParser.Parse("t", many)).Message);

        var longRole = "command \"x\"\nrole \"" + new string('r', AgentTemplateLimits.MaxRoleChars + 1) + "\"";
        Assert.Contains("longer than", Assert.Throws<AgentTemplateException>(() => AgentTemplateParser.Parse("t", longRole)).Message);
    }

    // ---------------- the store ----------------

    [Fact]
    public void List_OrdersByName_AndReportsABadFile_WithoutLosingTheOthers()
    {
        Write("beta.kdl", "command \"b\"");
        Write("Alpha.kdl", "command \"a\"");
        Write("gamma.kdl", "command \"g\"");
        Write("broken.kdl", "description \"no command here\"");
        Write("notes.txt", "ignored: not a .kdl file");

        var listing = Store().List();

        Assert.Equal(["Alpha", "beta", "gamma"], listing.Templates.Select(t => t.Name));
        var problem = Assert.Single(listing.Problems);
        Assert.Equal("broken", problem.Name);
        Assert.Equal("broken.kdl", problem.File);
        Assert.Contains("'command' is required", problem.Reason);
    }

    [Fact]
    public void List_OfAMissingDirectory_IsEmpty_NotAnError()
    {
        var listing = new AgentTemplateStore(() => Path.Combine(_dir, "absent")).List();
        Assert.Empty(listing.Templates);
        Assert.Empty(listing.Problems);
    }

    [Fact]
    public void List_RefusesAnOversizedFile_ByItsLength()
    {
        Write("huge.kdl", "command \"x\"\n// " + new string('x', AgentTemplateLimits.MaxFileBytes));
        var problem = Assert.Single(Store().List().Problems);
        Assert.Equal("huge", problem.Name);
        Assert.Contains("larger than", problem.Reason);
    }

    [Fact]
    public void List_ReadsAtMostTheCap_AndNamesTheRest()
    {
        for (var i = 0; i < AgentTemplateLimits.MaxTemplates + 2; i++)
            Write($"t{i:D3}.kdl", "command \"x\"");

        var listing = Store().List();

        Assert.Equal(AgentTemplateLimits.MaxTemplates, listing.Templates.Count);
        Assert.Equal(2, listing.Problems.Count);
        Assert.All(listing.Problems, p => Assert.Contains("not read", p.Reason));
        Assert.Equal(["t100", "t101"], listing.Problems.Select(p => p.Name));
    }

    [Fact]
    public void List_ReportsAFileThatIsNotUtf8()
    {
        File.WriteAllBytes(Path.Combine(_dir, "latin.kdl"), [0x63, 0x6F, 0xFF, 0xFE, 0x0A]);
        Assert.Contains("not UTF-8", Assert.Single(Store().List().Problems).Reason);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    /// <summary>
    /// A FIFO named like a template used to block the daemon in open(2) until a writer appeared, for
    /// good. It is reported, never read, and the listing (and a lookup) return at once.
    /// </summary>
    [SkippableFact]
    public async Task AFifo_IsReportedNotRead_AndNeitherListingNorLookupBlocks()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "mkfifo test runs on Linux");
        Write("good.kdl", "command \"x\"");
        Assert.Equal(0, mkfifo(Path.Combine(_dir, "pipe.kdl"), Convert.ToUInt32("600", 8)));
        var store = Store();

        var listing = await Task.Run(store.List).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(["good"], listing.Templates.Select(t => t.Name));
        var problem = Assert.Single(listing.Problems);
        Assert.Equal("pipe", problem.Name);
        Assert.Contains(AgentTemplateStore.NotRegular, problem.Reason);

        var (lookup, reason) = await Task.Run(() => (store.TryGet("pipe", out _, out var r), r)).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(AgentTemplateStore.Lookup.Invalid, lookup);
        Assert.Contains(AgentTemplateStore.NotRegular, reason);
    }

    /// <summary>A link to a directory or to a device is reported, never read (a device would read forever).</summary>
    [SkippableFact]
    public async Task ALinkToADirectoryOrADevice_IsReportedNotRead()
    {
        Skip.If(OperatingSystem.IsWindows(), "symbolic links and /dev need a Unix host");
        Write("good.kdl", "command \"x\"");
        var target = Path.Combine(_dir, "target-dir");
        Directory.CreateDirectory(target);
        File.CreateSymbolicLink(Path.Combine(_dir, "dirlink.kdl"), target);
        File.CreateSymbolicLink(Path.Combine(_dir, "zero.kdl"), "/dev/zero");
        Directory.CreateDirectory(Path.Combine(_dir, "folder.kdl"));

        var listing = await Task.Run(Store().List).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(["good"], listing.Templates.Select(t => t.Name));
        Assert.Equal(["dirlink", "folder", "zero"], listing.Problems.Select(p => p.Name));
        Assert.All(listing.Problems, p => Assert.Contains(AgentTemplateStore.NotRegular, p.Reason));
    }

    [Fact]
    public void AnEmptyFile_IsReported()
    {
        Write("empty.kdl", "");
        Assert.Contains("empty", Assert.Single(Store().List().Problems).Reason);
    }

    [Fact]
    public void TryGet_FindsByFileName_AndNeverTurnsABadNameIntoAPath()
    {
        Write("reviewer.kdl", Reviewer);
        Write("broken.kdl", "role \"x\"");
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        Write(Path.Combine("sub", "nested.kdl"), "command \"x\"");
        var store = Store();

        Assert.Equal(AgentTemplateStore.Lookup.Found, store.TryGet("reviewer", out var t, out _));
        Assert.Equal("claude", t!.Command[0]);
        Assert.Equal(AgentTemplateStore.Lookup.NotFound, store.TryGet("missing", out _, out _));
        Assert.Equal(AgentTemplateStore.Lookup.NotFound, store.TryGet("sub/nested", out _, out _));
        Assert.Equal(AgentTemplateStore.Lookup.NotFound, store.TryGet("../" + Path.GetFileName(_dir) + "/reviewer", out _, out _));
        Assert.Equal(AgentTemplateStore.Lookup.NotFound, store.TryGet(null, out _, out _));
        Assert.Equal(AgentTemplateStore.Lookup.Invalid, store.TryGet("broken", out _, out var reason));
        Assert.Contains("'command' is required", reason);
    }

    // ---------------- expansion ----------------

    private static AgentTemplate Template(string? role, params string[] command) =>
        new("t", "", command, role, null, new Dictionary<string, string>(), null);

    [Theory]
    [InlineData("review src/x.rs only")]
    [InlineData("say \"hi\" and 'bye'")]
    [InlineData("$(rm -rf ~) `id` ; | & > out")]
    [InlineData("line one\nline two\r\nline three")]
    [InlineData("{role} and {task} stay literal")]
    public void Expand_TheTaskIsExactlyOneArgument_AsWritten(string task)
    {
        var e = AgentTemplateExpander.Expand(Template("ROLE", "claude", "--append-system-prompt", "{role}", "{task}"), task, "/home/u");

        Assert.Equal("claude", e.Command);
        Assert.Equal(["--append-system-prompt", "ROLE", task], e.Args);
    }

    [Fact]
    public void Expand_ARoleTheCommandDoesNotPlace_GoesInFrontOfTheTask()
    {
        var e = AgentTemplateExpander.Expand(Template("You review.", "codex", "{task}"), "check x", "/h");
        Assert.Equal(["You review.\n\ncheck x"], e.Args);
    }

    [Fact]
    public void Expand_ATaskTheCommandDoesNotPlace_IsAppendedLast()
    {
        var e = AgentTemplateExpander.Expand(Template(null, "opencode", "--model", "m"), "do it", "/h");
        Assert.Equal(["--model", "m", "do it"], e.Args);
    }

    [Fact]
    public void Expand_AnEmptyPlaceholderArgument_IsDropped_NotPassedAsEmpty()
    {
        var e = AgentTemplateExpander.Expand(Template(null, "claude", "{role}", "{task}"), "", "/h");
        Assert.Empty(e.Args);
        var none = AgentTemplateExpander.Expand(Template(null, "claude"), null, "/h");
        Assert.Empty(none.Args);
    }

    [Fact]
    public void Expand_APlaceholderInsideAnArgument_IsReplacedThere()
    {
        var e = AgentTemplateExpander.Expand(Template(null, "opencode", "--prompt={task}"), "a b", "/h");
        Assert.Equal(["--prompt=a b"], e.Args);
    }

    [Fact]
    public void Expand_ResolvesAHomeRelativeCwd_AndCarriesTheEnv()
    {
        var t = AgentTemplateParser.Parse("reviewer", Reviewer);
        var e = AgentTemplateExpander.Expand(t, "x", "/home/u");
        Assert.Equal(Path.Combine("/home/u", "src"), e.Cwd);
        Assert.Equal("strict", e.Env["REVIEW_MODE"]);
    }

    // ---------------- where they live ----------------

    [Fact]
    public void Directory_IsTheDataRootsTemplatesFolder_SharedByEveryInstance()
    {
        var none = PathSettings.Resolve(_ => null, null, null, "/home/u");
        Assert.Equal(Path.Combine(BeagleTermPaths.ConfigRoot, "templates"), BeagleTermPaths.TemplatesDirectory(none));

        var moved = PathSettings.Resolve(_ => null, "/cfg/paths.conf", "data = /d\n", "/home/u");
        Assert.Equal("/d/templates", BeagleTermPaths.TemplatesDirectory(moved).Replace('\\', '/'));
        // Not per instance: a named instance's data directory moves, its templates do not.
        Assert.NotEqual(BeagleTermPaths.DataDirectoryFor("e2e", moved), Path.GetDirectoryName(BeagleTermPaths.TemplatesDirectory(moved)));
    }

    [Fact]
    public void KdlReader_ReadMoreArguments_StopsAtTheEndOfTheLine()
    {
        var reader = new KdlReader("command \"a\" \"b c\"\t\"d\"\nrole \"r\"");
        Assert.True(reader.TryReadNode(out var name, out var first));
        Assert.Equal("command", name);
        var rest = new List<string>();
        Assert.Equal(2, reader.ReadMoreArguments(rest));
        Assert.Equal(["a", "b c", "d"], new[] { first! }.Concat(rest));
        Assert.True(reader.TryReadNode(out var next, out var value));
        Assert.Equal(("role", "r"), (next, value));
        Assert.True(reader.IsAtEnd());
    }
}
