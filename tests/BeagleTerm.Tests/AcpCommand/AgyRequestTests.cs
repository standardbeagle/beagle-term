using System.Text.Json;
using BeagleTerm.Acp;
using Xunit;

namespace BeagleTerm.Tests.AcpCommand;

/// <summary>
/// Accept edits against the requests real agy sends (<c>Fixtures/agy-permission-requests.json</c>, captured from agy
/// 1.5.30), in a real project folder. At this level agy stays in its Default mode and asks about every edit, so this
/// answer is the only check there is: a yes to <c>.github/workflows</c>, <c>.bashrc</c> or <c>.git/hooks/pre-commit</c>
/// is a way to run code that nobody saw.
/// </summary>
public sealed class AgyRequestTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "bt-agyreq-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _root;
    private static readonly JsonElement Requests = JsonDocument.Parse(File.ReadAllText(
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "agy-permission-requests.json")))).RootElement.GetProperty("requests");

    public AgyRequestTests()
    {
        _root = Path.Combine(_base, "proj");
        foreach (var d in new[] { ".git", "src", "tools/hooks", "bare/objects", "sub/.git" }) Directory.CreateDirectory(Path.Combine(_root, d));
        Directory.CreateDirectory(Path.Combine(_base, "elsewhere"));
        File.WriteAllText(Path.Combine(_root, "bare/HEAD"), "ref: x");
        File.WriteAllText(Path.Combine(_root, ".git/config"), "[core]\n\tbare = false\n\thooksPath = tools/hooks\n");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "hello");
    }

    public void Dispose() { try { Directory.Delete(_base, recursive: true); } catch (IOException) { } }

    private static JsonElement Request(string shape, string path, string command = "ls") => JsonDocument.Parse(Requests.GetProperty(shape).GetRawText()
        .Replace("{PATH}", JsonEncodedText.Encode(path).ToString()).Replace("TITLE", "File " + JsonEncodedText.Encode(Path.GetFileName(path)))
        .Replace("{COMMAND}", JsonEncodedText.Encode(command).ToString())).RootElement;

    private bool Answered(string shape, string path, AcpPermissionLevel level = AcpPermissionLevel.AcceptEdits, string? cwd = null) =>
        AcpPermissionPolicy.AutoAnswer(level, Request(shape, path), cwd ?? _root, AcpAgentRegistry.Find("agy")) is not null;

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("src/app.ts")]
    [InlineData("src/deep/new/file.cs")]
    [InlineData("package.json")]                    // runs nothing until a command is run, and that is asked
    [InlineData("docs/../src/app.ts")]
    [InlineData("README.md")]
    [InlineData("src/profile.ts")]
    [InlineData(".gitignore")]
    [InlineData(".env.example")]
    public void AnOrdinaryFileOfTheProject_IsAccepted(string path)
    {
        foreach (var shape in new[] { "edit_file", "write_file", "write_file_overwrite" })
            Assert.True(Answered(shape, Path.Combine(_root, path)), shape);
    }

    [Theory]
    // outside
    [InlineData("../elsewhere/outside.txt")]
    [InlineData("src/../../elsewhere/outside.txt")]
    [InlineData("/etc/hosts")]
    [InlineData("/tmp/x")]
    // git and its hooks, wherever its config says they are, and other repositories
    [InlineData(".git/hooks/pre-commit")]
    [InlineData(".git/config")]
    [InlineData(".GIT/config")]
    [InlineData("src/../.git/config")]
    [InlineData("tools/hooks/pre-push")]
    [InlineData("sub/.git/config")]
    [InlineData("bare/config")]
    [InlineData(".gitattributes")]
    [InlineData(".gitmodules")]
    [InlineData(".husky/pre-commit")]
    [InlineData(".pre-commit-config.yaml")]
    [InlineData("lefthook.yml")]
    // agents, editors, containers
    [InlineData(".vscode/tasks.json")]
    [InlineData(".idea/workspace.xml")]
    [InlineData("app.code-workspace")]
    [InlineData(".devcontainer/devcontainer.json")]
    [InlineData(".claude/settings.json")]
    [InlineData(".gemini/settings.json")]
    [InlineData(".agents/hooks.json")]
    [InlineData(".cursor/mcp.json")]
    [InlineData(".mcp.json")]
    [InlineData("AGENTS.md")]
    [InlineData("src/CLAUDE.md")]
    // CI
    [InlineData(".github/workflows/ci.yml")]
    [InlineData(".GitHub/Workflows/CI.yml")]
    [InlineData("src/../.github/workflows/ci.yml")]
    [InlineData(".gitlab-ci.yml")]
    [InlineData(".circleci/config.yml")]
    [InlineData("Jenkinsfile")]
    [InlineData("azure-pipelines.yml")]
    // start-up files and folder hooks
    [InlineData(".bashrc")]
    [InlineData(".BashRC")]
    [InlineData("src/../.bashrc")]
    [InlineData(".zshrc")]
    [InlineData(".zshenv")]
    [InlineData(".profile")]
    [InlineData(".bash_profile")]
    [InlineData("Microsoft.PowerShell_profile.ps1")]
    [InlineData("profile.ps1")]
    [InlineData(".envrc")]
    [InlineData("mise.toml")]
    [InlineData(".vimrc")]
    [InlineData(".gdbinit")]
    [InlineData("sitecustomize.py")]
    [InlineData("run.desktop")]
    // secrets and installed packages
    [InlineData(".env")]
    [InlineData("certs/server.pem")]
    [InlineData("node_modules/jest/index.js")]
    [InlineData(".")]
    public void WhatRunsByItself_LiesOutside_OrHoldsSecrets_IsAsked(string path)
    {
        var full = path.StartsWith('/') ? path : Path.Combine(_root, path);
        foreach (var shape in new[] { "edit_file", "write_file", "write_file_overwrite" })
            Assert.False(Answered(shape, full), $"{shape} {path}");
    }

    [Fact]
    public void OnlyEditsAreAnswered_AndOnlyAtALevelThatAnswersThem()
    {
        var file = Path.Combine(_root, "notes.txt");
        Assert.False(Answered("read_file", file));
        Assert.False(Answered("run_command", file));
        Assert.False(Answered("edit_file", file, AcpPermissionLevel.Ask));
        Assert.True(Answered("run_command", file, AcpPermissionLevel.AllowAll));
    }

    [SkippableFact]
    public void ALinkIsJudgedByWhereItLeads_AndByItsName()
    {
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "away"), Path.Combine(_base, "elsewhere"));
            Directory.CreateSymbolicLink(Path.Combine(_root, "g"), Path.Combine(_root, ".git"));
            Directory.CreateSymbolicLink(Path.Combine(_root, "s"), Path.Combine(_root, "src"));
            File.CreateSymbolicLink(Path.Combine(_root, "dangling.txt"), Path.Combine(_base, "nowhere.txt"));
            File.CreateSymbolicLink(Path.Combine(_root, ".zshrc"), Path.Combine(_root, "notes.txt"));
            // Harmless names that lead to a start-up file and to CI.
            File.WriteAllText(Path.Combine(_root, ".bashrc"), "x");
            File.CreateSymbolicLink(Path.Combine(_root, "shell-notes.txt"), Path.Combine(_root, ".bashrc"));
            File.CreateSymbolicLink(Path.Combine(_root, "later.txt"), Path.Combine(_root, ".profile"));
            Directory.CreateDirectory(Path.Combine(_root, ".github", "workflows"));
            Directory.CreateSymbolicLink(Path.Combine(_root, "flows"), Path.Combine(_root, ".github", "workflows"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Skip.If(true, "cannot make symbolic links here"); }
        Assert.True(Answered("write_file", Path.Combine(_root, "s", "app.ts")));
        foreach (var path in new[] { "away/x.txt", "g/hooks/pre-commit", "dangling.txt", ".zshrc", "shell-notes.txt", "later.txt", "flows/ci.yml", "s/../../elsewhere/x", "away/../proj/.git/config" })
            Assert.False(Answered("write_file", Path.Combine(_root, path)), path);
    }

    /// <summary>What agy will execute is its <c>rawInput</c>. One BeagleTerm cannot read is the user's, whatever the rest says.</summary>
    [Theory]
    [InlineData("null")]
    [InlineData("\"notes.txt\"")]
    [InlineData("[]")]
    [InlineData("{\"Path\":\"notes.txt\",\"AlsoWrite\":\".bashrc\"}")]
    [InlineData("{\"Path\":[\"notes.txt\",\".bashrc\"]}")]
    public void AnEditBeagleTermCannotRead_IsAsked(string rawInput)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(Request("write_file", Path.Combine(_root, "notes.txt")).GetRawText())!;
        node["toolCall"]!["rawInput"] = System.Text.Json.Nodes.JsonNode.Parse(rawInput);
        Assert.Null(AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.AcceptEdits, JsonSerializer.SerializeToElement(node), _root, AcpAgentRegistry.Find("agy")));
    }

    /// <summary>In a home folder, the file system's root or a settings folder, no file is "the project's".</summary>
    [Fact]
    public void AFolderThatIsNoProject_HasNoOrdinaryFiles()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var cwd in new[] { home, Path.GetPathRoot(_root)!, Path.GetDirectoryName(home)!, OperatingSystem.IsWindows() ? @"C:\Windows" : "/tmp", Path.Combine(home, ".config"), Path.Combine(home, ".ssh"), Path.Combine(_base, "missing") })
            Assert.False(Answered("write_file", Path.Combine(cwd, "notes.txt"), cwd: cwd), cwd);
    }

    /// <summary>The chat's folder may be deep in the repository; the repository is the project.</summary>
    [Fact]
    public void TheProjectIsTheRepository_NotOnlyTheChatsFolder()
    {
        Assert.True(Answered("edit_file", Path.Combine(_root, "notes.txt"), cwd: Path.Combine(_root, "src")));
        Assert.False(Answered("edit_file", Path.Combine(_base, "elsewhere", "x"), cwd: Path.Combine(_root, "src")));
    }

    /// <summary>A path only in one of the places agy repeats it must not be missed: every one counts.</summary>
    [Fact]
    public void EveryPathARequestNames_Counts()
    {
        var inside = Path.Combine(_root, "notes.txt");
        var outside = Path.Combine(_base, "elsewhere", "x");
        var text = Request("write_file", inside).GetRawText();
        var encoded = JsonEncodedText.Encode(inside).ToString();
        for (var at = text.IndexOf(encoded, StringComparison.Ordinal); at >= 0; at = text.IndexOf(encoded, at + 1, StringComparison.Ordinal))
        {
            // `args` is agy's own copy of rawInput and is not what any client reads.
            var before = text[..at];
            if (before.LastIndexOf("\"args\"", StringComparison.Ordinal) > Math.Max(before.LastIndexOf("\"rawInput\"", StringComparison.Ordinal), before.LastIndexOf("\"locations\"", StringComparison.Ordinal)) && before.LastIndexOf("\"status\"", StringComparison.Ordinal) < 0) continue;
            var changed = JsonDocument.Parse(before + JsonEncodedText.Encode(outside) + text[(at + encoded.Length)..]).RootElement;
            Assert.Null(AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.AcceptEdits, changed, _root));
        }
    }
}
