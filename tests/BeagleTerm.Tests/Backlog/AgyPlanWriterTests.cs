using System.Text.Json;
using BeagleTerm.SessionServer.Backlog;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>What the second plan writer gives agy, and lets it do. That agy keeps to it was measured by hand (docs/design/backlog/READY.md).</summary>
public sealed class AgyPlanWriterTests : IDisposable
{
    private const string Head = "c0ffee";
    private readonly TestTempDir _temp = TestTempDir.Create("agy-plan");
    private readonly string _copy, _seen;

    public AgyPlanWriterTests()
    {
        (_copy, _seen) = (Path.Combine(_temp.Path, "copy"), Path.Combine(_temp.Path, "seen"));
        Directory.CreateDirectory(Path.Combine(_copy, "src"));
        Directory.CreateDirectory(Path.Combine(_copy, ".git"));
        File.WriteAllText(Path.Combine(_copy, "src", "a.cs"), "");
        File.WriteAllText(Path.Combine(_copy, ".git", "config"), "");
        Directory.CreateDirectory(_seen);
    }

    public void Dispose() => _temp.Dispose();

    private static BacklogItem Item => new()
    {
        Id = "bl_1", Project = "a", ProjectName = "A", Agent = BacklogAgents.Claude, Prompt = "the secret plan", Title = "t", Priority = BacklogPriority.Normal, State = BacklogStates.Entered,
    };

    /// <summary>An agy that writes down what it was given and gives <paramref name="answer"/>.</summary>
    private AgyPlanWriter Writer(string answer, string version = "1.6.4", int exit = 0)
    {
        var script = Path.Combine(_temp.Path, "agy.sh");
        File.WriteAllText(Path.Combine(_temp.Path, "answer.json"), answer);
        File.WriteAllText(script, $"""
            if [ "$1" = --version ]; then echo {version}; exit 0; fi
            pwd > '{_seen}/cwd'
            printf '%s\n' "$@" > '{_seen}/args'
            cp files.txt question.txt .agents/agents/*.md '{_seen}/'
            cat '{_temp.Path}/answer.json'
            exit {exit}
            """);
        return new AgyPlanWriter("/bin/sh", leading: [script]);
    }

    private Task<PlanAnswer> Ask(AgyPlanWriter writer, string? copy = null) =>
        writer.WriteAsync(new PlanRequest(Item, [], SharedFiles.For([]), new PlanNamedFiles([new("~/BRIEF.md", "the brief", false)], [], [], [])), copy ?? _copy, Head, CancellationToken.None);

    private string Seen(string file) => File.ReadAllText(Path.Combine(_seen, file));

    private static string Answer(string response, string status = "SUCCESS") => JsonSerializer.Serialize(new
    {
        status, response, duration_seconds = 2.5, usage = new { input_tokens = 1, output_tokens = 2, cache_read_tokens = 3 },
    });

    [Fact]
    public void Pictures_are_one_more_folder_it_may_read_and_only_when_there_are_some()
    {
        var with = string.Join('\n', AgyPlanWriter.Arguments("/w/copy", "/t/own", "/t/pictures"));
        Assert.Contains("read_file(/t/pictures", with);
        Assert.DoesNotContain("pictures", string.Join('\n', AgyPlanWriter.Arguments("/w/copy", "/t/own")));
        Assert.Contains("/t/pictures", AgyPlanWriter.AgentFile("/w/copy", "s", "/t/pictures"));
    }

    [Fact]
    public async Task It_asks_from_a_folder_of_its_own_with_one_tool_and_leaves_nothing_behind()
    {
        if (OperatingSystem.IsWindows()) return; // not used there
        var answer = await Ask(Writer(Answer("""Here: {"summary":"s","touches":["src/a.cs"]}""")));

        Assert.Equal(["src/a.cs"], answer.Plan!.Touches);
        Assert.Equal((AgyPlanWriter.Model, Head), (answer.Plan.WrittenBy, answer.Plan.CheckedCommit));
        Assert.Equal(new PlanUse(1, 2.5, 1, 3, 2, null), answer.Use);
        Assert.Equal("src/a.cs\n", Seen("files.txt"));
        Assert.Contains("the secret plan", Seen("question.txt"));
        Assert.Contains("the brief", Seen("question.txt"));
        var agent = Seen(AgyPlanWriter.AgentName + ".md");
        Assert.StartsWith("---\nname: beagle-planner\n", agent);
        Assert.Contains("\ntools: [read_file]\nexcludeDefaultComponents: true\ninheritCustomizations: false\n---\n", agent);
        Assert.Contains(_copy, agent);
        Assert.Contains("when the task names a file anywhere else, do not open it", agent);

        var args = Seen("args");
        Assert.DoesNotContain("the secret plan", args);
        Assert.DoesNotContain("--add-dir", args);
        Assert.Contains("--no-server", args);
        Assert.Contains(AgyPlanWriter.Model, args);
        var own = Seen("cwd").Trim();
        Assert.NotEqual(_copy, own);
        Assert.False(Directory.Exists(own));
    }

    [Fact]
    public void It_may_read_the_copy_and_its_own_folder_and_nothing_else()
    {
        var args = AgyPlanWriter.Arguments("/w/copy", "/t/own");
        var rules = JsonDocument.Parse(args[args.IndexOf("--settings") + 1]).RootElement.GetProperty("permissions");
        Assert.Equal(["read_file(/w/copy)", "read_file(/t/own)"], rules.GetProperty("allow").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["command(*)", "write_file(*)", "edit_file(*)", "mcp(*)", "read_url(*)"], rules.GetProperty("deny").EnumerateArray().Select(e => e.GetString()));
    }

    [Theory]
    [InlineData("1.6.3")]
    [InlineData("nonsense")]
    public async Task An_agy_not_known_to_keep_to_reading_is_not_asked(string version)
    {
        if (OperatingSystem.IsWindows()) return;
        var answer = await Ask(Writer(Answer("{}"), version));
        Assert.Contains("update it", answer.Problem);
        Assert.False(answer.Begun);
        Assert.False(File.Exists(Path.Combine(_seen, "args")));
    }

    [Theory]
    [InlineData("/w/*")]
    [InlineData("/w/a) b")]
    [InlineData("/w/a\nb")]
    public async Task A_folder_whose_name_would_say_more_in_a_rule_is_not_read(string copy)
    {
        var answer = await Ask(new AgyPlanWriter("/nowhere/agy"), copy);
        Assert.Contains("a folder with this name", answer.Problem);
        Assert.False(answer.Begun);
    }

    /// <summary>What agy says when it was refused a file, when it was cut off, and when its answer is no answer.</summary>
    [Theory]
    [InlineData("", "SUCCESS", 0)]
    [InlineData("{\"summary\":\"s\"}", "ERROR", 0)]
    [InlineData("{\"summary\":\"s\"}", "SUCCESS", 1)]
    [InlineData("large", "SUCCESS", 0)]
    public async Task Anything_but_a_whole_answer_is_none_and_still_counts_as_a_try(string response, string status, int exit)
    {
        if (OperatingSystem.IsWindows()) return;
        if (response == "large") response = "{\"summary\":\"" + new string('x', ClaudePlanWriter.MaxAnswer) + "\"}";
        var answer = await Ask(Writer(Answer(response, status), exit: exit));
        Assert.Null(answer.Plan);
        Assert.Equal("The planning agent gave no answer", answer.Problem);
        Assert.True(answer.Begun);
        Assert.Equal(1, answer.Use!.Tries);
    }

    /// <summary>As agy 1.6.4 answers when the task names a file outside the project and it tries to read it.</summary>
    [Fact]
    public async Task A_refused_read_is_named_as_the_reason()
    {
        if (OperatingSystem.IsWindows()) return;
        var answer = await Ask(Writer("""{"status":"SUCCESS","response":"","denied_actions":[{"action":"read_file","display_name":"ReadFile"}]}"""));
        Assert.Null(answer.Plan);
        Assert.Equal("The planning agent tried to read a file outside the project", answer.Problem);
        Assert.True(answer.Begun);
    }
}
