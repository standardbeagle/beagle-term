using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.SessionServer.BuildStatus;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.BuildStatus;

/// <summary>
/// The window's build chip (docs/features/build-status.md): what a binary says it is (<see cref="BuildInfo"/>), what
/// a deploy pipeline's status file may say and how the daemon bounds it (<see cref="DeployStatusFile"/>), the
/// daemon's verdicts on it (<see cref="BuildStatusRpcHandler"/>), and the GUI's relay (<see cref="BuildStatusHandler"/>).
/// </summary>
public sealed class BuildInfoTests
{
    [Fact]
    public void SourceLinksSuffix_IsTheCommit()
    {
        var b = BuildInfo.Parse("1.4.1+6F8CE3188547D523F3BA2C834958F83B71A59361", "2026-12-13T09:12:00+01:00");
        Assert.Equal("1.4.1", b.Version);
        Assert.Equal("6f8ce3188547d523f3ba2c834958f83b71a59361", b.Commit);
        Assert.Equal("6f8ce31", b.ShortCommit);
        Assert.Equal(DateTimeOffset.Parse("2026-12-13T08:12:00Z"), b.CommitDate);
    }

    [Theory]
    [InlineData("1.2.0-beta.1+build.5", "1.2.0-beta.1+build.5")]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData(null, "unknown")]
    public void ASuffixThatIsNotACommit_StaysPartOfTheVersion(string? raw, string version)
    {
        var b = BuildInfo.Parse(raw, null);
        Assert.Equal(version, b.Version);
        Assert.Null(b.Commit);
        Assert.Null(b.CommitDate);
    }

    [Fact]
    public void AnUnparseableDate_IsUnknown_NotGuessed() =>
        Assert.Null(BuildInfo.Parse("1.0.0", "yesterday").CommitDate);

    [Theory]
    [InlineData("6f8ce31", "6f8ce3188547d523f3ba2c834958f83b71a59361", true)]
    [InlineData("6F8CE3188547", "6f8ce31", true)]
    [InlineData("6f8ce32", "6f8ce3188547d523f3ba2c834958f83b71a59361", false)]
    [InlineData("6f8c", "6f8ce31", false)]
    [InlineData(null, "6f8ce31", false)]
    public void SameCommit_AcceptsAbbreviations(string? a, string? b, bool same) =>
        Assert.Equal(same, BuildInfo.SameCommit(a, b));

    [Fact]
    public void OnlyADevelopmentBuild_SaysWhatItIs()
    {
        var release = BuildInfo.Parse("1.4.1", null);
        Assert.False(release.IsDevelopment);
        var development = release with { Channel = "development" };
        Assert.True(development.IsDevelopment);
        Assert.True(BeagleTerm.App.Updates.AppUpdates.Allowed(release, null));
        Assert.False(BeagleTerm.App.Updates.AppUpdates.Allowed(release, "OFF"));
        Assert.False(BeagleTerm.App.Updates.AppUpdates.Allowed(development, null));
        // Neither the tests' build nor a release sets BEAGLE_BUILD_CHANNEL; scripts/push-windows.sh does.
        Assert.Null(BuildInfo.Of(typeof(BuildStatusHandler).Assembly).Channel);
    }

    [Fact]
    public void TheDaemonsOwnAssembly_HasAVersion() =>
        Assert.False(string.IsNullOrWhiteSpace(BuildInfo.Of(typeof(BuildStatusRpcHandler).Assembly).Version));
}

public sealed class DeployStatusFileTests : IDisposable
{
    private readonly TestTempDir _dirTemp = TestTempDir.Create("deploy-status");
    private string _dir => _dirTemp.Path;
    private string PathOf(string name) => Path.Combine(_dir, name);

    public DeployStatusFileTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => _dirTemp.Dispose();

    private const string Sample = """
        {
          "version": 1,
          "source": "github:standardbeagle/beagle-term",
          "updatedAt": "2026-12-13T15:00:00Z",
          "summary": "3 change(s) merged since the deployed build; 2 waiting for Windows CI (24 queued)",
          "deployed": {
            "commit": "217F0A234D0605D085356F5441935BF10192A721",
            "changes": [ { "number": 290, "title": "perf(e2e): build only what runs", "url": "https://github.com/x/y/pull/290" } ]
          },
          "pending": [
            { "number": 305, "title": "fix: WSL-hang spec", "url": "https://github.com/x/y/pull/305", "commit": "ea1e9f3ca8b6f94bce5317063299655e8fc251df",
              "mergedAt": "2026-12-13T15:55:38Z", "state": "waiting-ci", "reason": "Waiting for Windows CI (24 queued)" },
            { "number": 300, "title": "fix(fleet): reload", "state": "ci-failed" }
          ]
        }
        """;

    [Fact]
    public void NoFile_IsNotConfigured_NotAnError()
    {
        var (status, error) = DeployStatusFile.Read(PathOf("missing.json"));
        Assert.Null(status);
        Assert.Null(error);
    }

    [Fact]
    public void AWrittenFile_IsReadWhole()
    {
        File.WriteAllText(PathOf("s.json"), Sample);
        var (status, error) = DeployStatusFile.Read(PathOf("s.json"));
        Assert.Null(error);
        Assert.NotNull(status);
        Assert.Equal("github:standardbeagle/beagle-term", status!.Source);
        Assert.Equal("217f0a234d0605d085356f5441935bf10192a721", status.DeployedCommit);
        Assert.Equal(DateTimeOffset.Parse("2026-12-13T15:00:00Z"), status.UpdatedAt);
        Assert.Equal(290, Assert.Single(status.Changes).Number);
        Assert.Equal(2, status.Pending.Count);
        Assert.Equal("waiting-ci", status.Pending[0].State);
        Assert.Equal("Waiting for Windows CI (24 queued)", status.Pending[0].Reason);
        Assert.Equal("ci-failed", status.Pending[1].State);
        Assert.Null(status.Pending[1].Reason);
    }

    [Fact]
    public void AFileWithNoTime_IsDatedByTheFileItself()
    {
        File.WriteAllText(PathOf("s.json"), """{ "pending": [] }""");
        var (status, _) = DeployStatusFile.Read(PathOf("s.json"));
        Assert.NotNull(status!.UpdatedAt);
    }

    [Fact]
    public void TheFilesWord_IsBounded()
    {
        var items = string.Join(",", Enumerable.Range(1, 150).Select(i =>
            $$"""{ "number": {{i}}, "title": "t{{i}}\u0007\u001b[31m", "url": "javascript:alert(1)", "state": "rm -rf", "commit": "not-a-sha" }"""));
        var longTitle = new string('x', 1000);
        var (status, error) = DeployStatusFile.Parse($$"""
            { "pending": [ {{items}} ], "deployed": { "changes": [ { "title": "{{longTitle}}", "url": "https://ok.example/a" } ] } }
            """);
        Assert.Null(error);
        Assert.Equal(DeployStatusFile.MaxItems, status!.Pending.Count);
        var first = status.Pending[0];
        Assert.Equal("waiting", first.State);
        Assert.Null(first.Change.Url);
        Assert.Null(first.Change.Commit);
        Assert.DoesNotContain(first.Change.Title, char.IsControl);
        var change = Assert.Single(status.Changes);
        Assert.Equal(DeployStatusFile.MaxTitle, change.Title.Length);
        Assert.EndsWith("…", change.Title);
        Assert.Equal("https://ok.example/a", change.Url);
    }

    [Fact]
    public void AnEntryWithNothingToShow_IsDropped()
    {
        var (status, _) = DeployStatusFile.Parse("""{ "pending": [ {}, 7, { "state": "ready" }, { "number": 9 } ] }""");
        var only = Assert.Single(status!.Pending);
        Assert.Equal("#9", only.Change.Title);
    }

    [Theory]
    [InlineData("not json", DeployStatusFile.Invalid)]
    [InlineData("[1,2]", DeployStatusFile.Invalid)]
    [InlineData("""{ "version": 2 }""", DeployStatusFile.Unsupported)]
    public void ABadFile_IsAnAllowlistedCode(string text, string code)
    {
        var (status, error) = DeployStatusFile.Parse(text);
        Assert.Null(status);
        Assert.Equal(code, error);
    }

    [Fact]
    public void AnOversizedFile_IsRefusedBeforeItIsRead()
    {
        File.WriteAllText(PathOf("big.json"), "{\"summary\":\"" + new string('a', (int)DeployStatusFile.MaxBytes) + "\"}");
        var (status, error) = DeployStatusFile.Read(PathOf("big.json"));
        Assert.Null(status);
        Assert.Equal(DeployStatusFile.TooLarge, error);
    }
}

public sealed class BuildStatusRpcHandlerTests : IDisposable
{
    private readonly TestTempDir _fileTemp = TestTempDir.Create("build-status");
    private string _file => _fileTemp.File("build-status.json");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-13T16:00:00Z"));
    private static readonly BuildInfo Running = BuildInfo.Parse("1.4.1+217f0a234d0605d085356f5441935bf10192a721", "2026-12-13T09:00:00Z");

    public void Dispose() => _fileTemp.Dispose();

    private JsonElement Answer(BuildInfo? build = null)
    {
        var handler = new BuildStatusRpcHandler(() => _file, _time, build ?? Running);
        return JsonSerializer.SerializeToElement(handler.Answer());
    }

    [Fact]
    public void WithNoPipeline_ItIsTheBuildAlone()
    {
        var a = Answer();
        Assert.Equal("1.4.1", a.GetProperty("build").GetProperty("version").GetString());
        Assert.Equal("217f0a2", a.GetProperty("build").GetProperty("shortCommit").GetString());
        Assert.Equal(JsonValueKind.Null, a.GetProperty("deploy").ValueKind);
        Assert.Equal(JsonValueKind.Null, a.GetProperty("deployError").ValueKind);
    }

    [Fact]
    public void TheDaemonSays_WhetherTheFileIsFresh_AndWhetherItDescribesThisBuild()
    {
        File.WriteAllText(_file, """{ "updatedAt": "2026-12-13T15:00:00Z", "deployed": { "commit": "217f0a2" }, "pending": [ { "title": "a", "state": "waiting-ci" } ] }""");
        var deploy = Answer().GetProperty("deploy");
        Assert.False(deploy.GetProperty("stale").GetBoolean());
        Assert.True(deploy.GetProperty("describesRunning").GetBoolean());
        Assert.Equal("waiting-ci", deploy.GetProperty("pending")[0].GetProperty("state").GetString());

        _time.Advance(BuildStatusRpcHandler.StaleAfter);
        Assert.True(Answer().GetProperty("deploy").GetProperty("stale").GetBoolean());

        var other = BuildInfo.Parse("1.4.2+ea1e9f3ca8b6f94bce5317063299655e8fc251df", null);
        Assert.False(Answer(other).GetProperty("deploy").GetProperty("describesRunning").GetBoolean());

        var unstamped = BuildInfo.Parse("1.0.0", null);
        Assert.Equal(JsonValueKind.Null, Answer(unstamped).GetProperty("deploy").GetProperty("describesRunning").ValueKind);
    }

    [Fact]
    public void ABrokenFile_IsReportedByCode_AndTheBuildStillAnswers()
    {
        File.WriteAllText(_file, "{ nope");
        var a = Answer();
        Assert.Equal("invalid", a.GetProperty("deployError").GetString());
        Assert.Equal("1.4.1", a.GetProperty("build").GetProperty("version").GetString());
    }
}

public sealed class BuildStatusHandlerTests
{
    private readonly RecordingTransport _transport = new();
    private static readonly BuildInfo AppBuild = BuildInfo.Parse("1.4.1+217f0a234d0605d085356f5441935bf10192a721", null);

    private BuildStatusHandler Handler(Func<CancellationToken, Task<JsonElement?>> askDaemon) =>
        new(new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), askDaemon, AppBuild);

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    [Fact]
    public async Task TheDaemonsAnswer_IsPassedOn_WithTheAppsBuild_AndTheRequestsIds()
    {
        var daemon = Json("""{ "build": { "version": "1.4.1" }, "deploy": { "pending": [] }, "deployError": null }""");
        await Handler(_ => Task.FromResult<JsonElement?>(daemon)).HandleAsync(Json("""{ "correlationId": "c1" }"""));

        var (type, payload) = _transport.Single();
        Assert.Equal("build:status:result", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("217f0a2", payload.GetProperty("app").GetProperty("shortCommit").GetString());
        Assert.Equal("1.4.1", payload.GetProperty("daemon").GetProperty("version").GetString());
        Assert.Equal(JsonValueKind.Object, payload.GetProperty("deploy").ValueKind);
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("deployError").ValueKind);
    }

    [Fact]
    public async Task NoDaemon_IsAnAllowlistedCode_AndTheAppsBuildStillShows()
    {
        await Handler(_ => throw new IOException("pipe /secret/path broke")).HandleAsync(Json("""{ "correlationId": "c2" }"""));
        var (type, payload) = _transport.Single();
        Assert.Equal("build:status:result", type);
        Assert.Equal(BuildStatusHandler.DaemonUnavailable, payload.GetProperty("deployError").GetString());
        Assert.Equal("1.4.1", payload.GetProperty("app").GetProperty("version").GetString());
        Assert.DoesNotContain("secret", payload.GetRawText());
    }

    [Fact]
    public async Task ADaemonsUnknownErrorCode_IsNotPassedOnVerbatim()
    {
        var daemon = Json("""{ "build": null, "deploy": null, "deployError": "System.IO.IOException: C:\\Users\\me" }""");
        await Handler(_ => Task.FromResult<JsonElement?>(daemon)).HandleAsync(Json("""{ "correlationId": "c3" }"""));
        Assert.Equal("invalid", _transport.Single().Payload.GetProperty("deployError").GetString());
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public (string Type, JsonElement Payload) Single()
        {
            using var doc = JsonDocument.Parse(Assert.Single(_messages));
            return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
        }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
