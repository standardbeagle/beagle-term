using BeagleTerm.SessionServer.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// <c>procinfo.claudeSessionCwd</c>'s lookup: a lost terminal whose record predates recorded start
/// directories is restarted where its claude conversation ran, as that conversation's own file on
/// the host records it. The id is client-supplied, so it never leaves the projects directory.
/// </summary>
public sealed class ClaudeSessionDirectoryTests : IDisposable
{
    private const string Id = "3de68b43-0f5c-4a3e-9d2b-0123456789ab";

    private readonly TestTempDir _tempTmp = TestTempDir.Create("claude-cwd");
    private string _temp => _tempTmp.Path;
    private readonly string _projects;
    private readonly string _work;

    public ClaudeSessionDirectoryTests()
    {
        _projects = Path.Combine(_temp, "home", ".claude", "projects");
        _work = Path.Combine(_temp, "src", "my-proj");
        Directory.CreateDirectory(_projects);
        Directory.CreateDirectory(_work);
    }

    public void Dispose()
    {
        _tempTmp.Dispose();
    }

    private static string Line(string sessionId, string? cwd, string type = "user") =>
        cwd is null
            ? $"{{\"type\":\"{type}\",\"sessionId\":\"{sessionId}\"}}"
            : $"{{\"type\":\"{type}\",\"sessionId\":\"{sessionId}\",\"cwd\":{System.Text.Json.JsonSerializer.Serialize(cwd)}}}";

    private string WriteConversation(string projectDir, params string[] lines)
    {
        var dir = Path.Combine(_projects, projectDir);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, Id + ".jsonl");
        File.WriteAllText(file, string.Join("\n", lines) + "\n");
        return file;
    }

    [Fact]
    public void Finds_the_directory_the_conversation_recorded()
    {
        WriteConversation(ClaudeSessionDirectory.Encode(_work),
            "{\"type\":\"summary\",\"summary\":\"x\"}",
            "not json at all",
            Line(Id, _work));

        var answer = ClaudeSessionDirectory.Locate(_projects, Id);

        Assert.Equal(_work, answer.Cwd);
        Assert.Equal("found", answer.Reason);
    }

    [SkippableFact]
    public void Finds_it_from_the_folder_of_another_account_whose_projects_is_a_link()
    {
        Skip.If(OperatingSystem.IsWindows(), "links need a privilege there");
        WriteConversation(ClaudeSessionDirectory.Encode(_work), Line(Id, _work));
        var account = Directory.CreateDirectory(Path.Combine(_temp, "home", ".claude-accounts", "ai")).FullName;
        Directory.CreateSymbolicLink(ClaudeSessionDirectory.ProjectsRootIn(account), _projects);

        Assert.Equal(_work, ClaudeSessionDirectory.Locate(ClaudeSessionDirectory.ProjectsRootIn(account), Id).Cwd);
    }

    [Fact]
    public void Prefers_the_cwd_whose_encoding_names_its_project_directory()
    {
        // A later line records a directory the conversation cd'd into; the start is the one the
        // project directory is named for.
        var later = Path.Combine(_temp, "src");
        WriteConversation(ClaudeSessionDirectory.Encode(_work), Line(Id, later), Line(Id, _work));

        Assert.Equal(_work, ClaudeSessionDirectory.Locate(_projects, Id).Cwd);
    }

    [Fact]
    public void Ignores_lines_of_another_session()
    {
        WriteConversation(ClaudeSessionDirectory.Encode(_work), Line("11111111-2222-3333-4444-555555555555", _work));

        var answer = ClaudeSessionDirectory.Locate(_projects, Id);
        Assert.Null(answer.Cwd);
        Assert.Equal("no-cwd", answer.Reason);
    }

    [Fact]
    public void A_directory_that_no_longer_exists_is_not_offered()
    {
        var gone = Path.Combine(_temp, "src", "gone");
        WriteConversation(ClaudeSessionDirectory.Encode(gone), Line(Id, gone));

        var answer = ClaudeSessionDirectory.Locate(_projects, Id);
        Assert.Null(answer.Cwd);
        Assert.Equal("missing-dir", answer.Reason);
    }

    [Fact]
    public void An_unknown_conversation_is_not_found()
    {
        var answer = ClaudeSessionDirectory.Locate(_projects, Id);
        Assert.Null(answer.Cwd);
        Assert.Equal("not-found", answer.Reason);
        Assert.Equal("not-found", ClaudeSessionDirectory.Locate(Path.Combine(_temp, "nowhere"), Id).Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../../../etc/passwd")]
    [InlineData("..")]
    [InlineData("3de68b43-0f5c-4a3e-9d2b-0123456789ab/../../x")]
    [InlineData("3de68b43-0f5c-4a3e-9d2b-0123456789ab.jsonl")]
    [InlineData("*")]
    public void A_client_id_that_is_not_a_uuid_never_becomes_a_path(string? id)
    {
        // A file the traversal would reach, if it were followed.
        File.WriteAllText(Path.Combine(_temp, "home", ".claude", "x.jsonl"), Line(Id, _work));

        var answer = ClaudeSessionDirectory.Locate(_projects, id);
        Assert.Null(answer.Cwd);
        Assert.Equal("invalid-id", answer.Reason);
    }

    [Fact]
    public void A_project_directory_that_links_outside_the_root_is_not_followed()
    {
        // The conversation lives outside the projects directory; a link inside points at it.
        var outside = Path.Combine(_temp, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, Id + ".jsonl"), Line(Id, _work) + "\n");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_projects, ClaudeSessionDirectory.Encode(_work)), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // this host cannot make links; nothing to contain
        }

        var answer = ClaudeSessionDirectory.Locate(_projects, Id);
        Assert.Null(answer.Cwd);
        Assert.Equal("not-found", answer.Reason);
    }

    [Fact]
    public void A_conversation_file_that_links_outside_the_root_is_not_followed()
    {
        var outside = Path.Combine(_temp, "outside.jsonl");
        File.WriteAllText(outside, Line(Id, _work) + "\n");
        var dir = Path.Combine(_projects, ClaudeSessionDirectory.Encode(_work));
        Directory.CreateDirectory(dir);
        try
        {
            File.CreateSymbolicLink(Path.Combine(dir, Id + ".jsonl"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        Assert.Null(ClaudeSessionDirectory.Locate(_projects, Id).Cwd);
    }

    [Fact]
    public void Reads_no_further_than_its_bound()
    {
        // The only line naming the cwd starts past the read bound.
        var dir = Path.Combine(_projects, ClaudeSessionDirectory.Encode(_work));
        Directory.CreateDirectory(dir);
        using (var w = new StreamWriter(Path.Combine(dir, Id + ".jsonl")))
        {
            var filler = "{\"type\":\"x\",\"pad\":\"" + new string('a', 1000) + "\"}";
            for (var written = 0; written <= ClaudeSessionDirectory.MaxReadBytes; written += filler.Length + 1) w.WriteLine(filler);
            w.WriteLine(Line(Id, _work));
        }

        Assert.Null(ClaudeSessionDirectory.Locate(_projects, Id).Cwd);
    }

    [Fact]
    public void Encodes_a_cwd_the_way_claude_code_names_its_project_directory()
    {
        Assert.Equal("-home-u-work-my-proj", ClaudeSessionDirectory.Encode("/home/u/work/my.proj"));
        Assert.Equal("C--Users-u-src", ClaudeSessionDirectory.Encode(@"C:\Users\u\src"));
    }
}
