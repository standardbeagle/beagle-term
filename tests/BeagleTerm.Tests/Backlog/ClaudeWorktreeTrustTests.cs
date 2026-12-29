using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>One folder is trusted in the file every running Claude session writes too: nothing else in it may change or get lost.</summary>
public sealed class ClaudeWorktreeTrustTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("claude-trust");
    private string Config => Path.Combine(_dir.Path, ".claude.json");
    private string Lock => Config + ".lock";

    public void Dispose() => _dir.Dispose();

    private Task<bool> Trust(string folder, TimeSpan? wait = null) => ClaudeWorktreeTrust.TrustAsync(Config, folder, CancellationToken.None, wait);

    [Fact]
    public async Task Only_that_folder_is_trusted_and_all_else_stays_as_it_was()
    {
        const string before = """{"big":12345678901234567890,"cost":1.10,"text":"é <b> 😀","projects":{"/w/main":{"hasTrustDialogAccepted":false,"lastCost":0.50},"/w/own":{"allowedTools":[]}}}""";
        File.WriteAllText(Config, before);

        Assert.True(await Trust("/w/own"));

        var expected = JsonNode.Parse(before)!;
        expected["projects"]!["/w/own"]!["hasTrustDialogAccepted"] = true;
        Assert.Equal(expected.ToJsonString(), JsonNode.Parse(File.ReadAllText(Config))!.ToJsonString());
        Assert.False(Directory.Exists(Lock));
        Assert.Equal([Config], Directory.GetFileSystemEntries(_dir.Path));
    }

    [Fact]
    public async Task The_file_stays_the_owners_alone()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Config, "{}");
        File.SetUnixFileMode(Config, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.True(await Trust("/w/own"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Config));
    }

    [Fact]
    public async Task Many_at_once_lose_nothing()
    {
        File.WriteAllText(Config, "{}");
        var done = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => Trust($"/w/{i}", TimeSpan.FromSeconds(60)))));
        Assert.All(done, Assert.True);
        Assert.Equal(20, JsonDocument.Parse(File.ReadAllText(Config)).RootElement.GetProperty("projects").EnumerateObject().Count());
    }

    /// <summary>Looked at as its holder let go of it: taken for an old one, the lock the next writer has just made would be removed.</summary>
    [Fact]
    public void A_lock_that_is_gone_was_not_left_behind() => Assert.False(ClaudeWorktreeTrust.IsLeftBehind(Lock));

    /// <summary>On Windows the file is gone for a moment while a session replaces it, which it does under the lock.</summary>
    [Fact]
    public async Task A_file_that_is_gone_while_another_holds_the_lock_is_waited_for()
    {
        Directory.CreateDirectory(Lock);
        var waits = Trust("/w/own", TimeSpan.FromSeconds(60));
        File.WriteAllText(Config, "{}");
        Directory.Delete(Lock);

        Assert.True(await waits);
    }

    [Fact]
    public async Task What_a_session_writes_under_the_lock_is_kept()
    {
        File.WriteAllText(Config, "{}");
        Directory.CreateDirectory(Lock);
        var waits = Trust("/w/own", TimeSpan.FromSeconds(60));
        File.WriteAllText(Config, """{"theme":"dark"}""");
        Directory.Delete(Lock);

        Assert.True(await waits);
        var config = JsonDocument.Parse(File.ReadAllText(Config)).RootElement;
        Assert.Equal("dark", config.GetProperty("theme").GetString());
        Assert.True(config.GetProperty("projects").GetProperty("/w/own").GetProperty("hasTrustDialogAccepted").GetBoolean());
    }

    [Fact]
    public async Task A_lock_that_is_held_is_respected_and_one_left_behind_is_not()
    {
        File.WriteAllText(Config, "{}");
        Directory.CreateDirectory(Lock);
        Assert.False(await Trust("/w/own", TimeSpan.Zero));
        Assert.Equal("{}", File.ReadAllText(Config));
        Assert.True(Directory.Exists(Lock));

        Directory.SetLastWriteTimeUtc(Lock, DateTime.UtcNow - ClaudeWorktreeTrust.StaleAfter - TimeSpan.FromMinutes(1));
        Assert.True(await Trust("/w/own", TimeSpan.FromSeconds(60)));
        Assert.False(Directory.Exists(Lock));
    }

    [Theory]
    [InlineData("{\"projects\":")]
    [InlineData("[]")]
    [InlineData("{\"projects\":[]}")]
    [InlineData("{\"projects\":{\"/w/own\":7}}")]
    public async Task A_file_it_does_not_understand_is_left_alone(string content)
    {
        File.WriteAllText(Config, content);
        Assert.False(await Trust("/w/own"));
        Assert.Equal(content, File.ReadAllText(Config));
        Assert.False(Directory.Exists(Lock));
    }

    [Fact]
    public async Task Without_a_file_none_is_made()
    {
        Assert.False(await Trust("/w/own"));
        Assert.Empty(Directory.GetFileSystemEntries(_dir.Path));
    }

    [Fact]
    public void The_file_is_the_one_of_the_account_claude_starts_on()
    {
        Assert.Equal(Path.Combine(_dir.Path, ".claude.json"), ClaudeWorktreeTrust.ConfigFile(_dir.Path));
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json"), ClaudeWorktreeTrust.ConfigFile(""));
    }
}
