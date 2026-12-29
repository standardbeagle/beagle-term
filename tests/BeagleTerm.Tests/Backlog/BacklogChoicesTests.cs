using BeagleTerm.SessionServer.Backlog;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>What the daemon remembers of the user's last adds: across a restart, bounded, and never at the cost of a file it can't read.</summary>
public sealed class BacklogChoicesTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-choices");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private string File_ => Path.Combine(_temp.Path, "data", "backlog-choices.json");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_last_choice_per_project_and_the_last_host_outlive_a_restart()
    {
        var first = new BacklogChoices(File_, _time);
        await first.ChoseAsync("repo:/w/a", BacklogAgents.Claude, BacklogPriority.Normal);
        _time.Advance(TimeSpan.FromMinutes(1));
        await first.ChoseAsync("repo:/w/b", BacklogAgents.Agy, BacklogPriority.High);
        _time.Advance(TimeSpan.FromMinutes(1));
        await first.ChoseAsync("repo:/w/a", BacklogAgents.Agy, BacklogPriority.Low);
        await first.ChoseHostAsync("dev@build:22");

        var again = new BacklogChoices(File_, _time);

        Assert.Equal([("repo:/w/a", "agy", "low"), ("repo:/w/b", "agy", "high")], again.Projects.Select(c => (c.Project, c.Agent, c.Priority)));
        Assert.Equal("dev@build:22", again.Host!.Host);
    }

    [Fact]
    public async Task A_choice_that_left_the_agent_open_outlives_a_restart_with_its_priority()
    {
        await new BacklogChoices(File_, _time).ChoseAsync("repo:/w/a", null, BacklogPriority.High);
        var one = Assert.Single(new BacklogChoices(File_, _time).Projects);
        Assert.Equal((null, "high"), (one.Agent, one.Priority));
    }

    [Fact]
    public async Task Past_the_bound_the_oldest_choice_goes()
    {
        var choices = new BacklogChoices(null, _time);
        for (var i = 0; i <= BacklogChoices.MaxProjects; i++)
        {
            await choices.ChoseAsync($"repo:/w/{i}", BacklogAgents.Claude, BacklogPriority.Normal);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal(BacklogChoices.MaxProjects, choices.Projects.Count);
        Assert.DoesNotContain(choices.Projects, c => c.Project == "repo:/w/0");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"version":99,"projects":[]}""")]
    public async Task A_file_it_cannot_read_is_left_as_it_is(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
        await File.WriteAllTextAsync(File_, content);
        var choices = new BacklogChoices(File_, _time);
        await choices.ChoseAsync("repo:/w/a", BacklogAgents.Claude, BacklogPriority.Normal);
        Assert.Single(choices.Projects);
        Assert.Equal(content, await File.ReadAllTextAsync(File_));
    }
}
