using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.Updates;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Updates;

/// <summary>
/// The window's side of a deploy push's warning. The exchange with the script's own functions is held by
/// tests/Statewalk/models/deploy-update-notice.kdl.
/// </summary>
public sealed class UpdateNoticeTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("updatenotice");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly UpdateNotice _notice;
    private readonly List<(UpdateNotice.Pending? Notice, bool NotSaved)> _told = [];

    public UpdateNoticeTests()
    {
        _notice = new UpdateNotice(_dir.Path, _time);
        _notice.Changed += (n, notSaved) => _told.Add((n, notSaved));
    }

    public void Dispose()
    {
        _notice.Dispose();
        _dir.Dispose();
    }

    private string NoticeFile => Path.Combine(_dir.Path, UpdateNotice.NoticeFileName);
    private string AnswerFile => Path.Combine(_dir.Path, UpdateNotice.AnswerFileName);

    private void Write(string id, string? choice = null, int goesInSec = 60)
    {
        var now = _time.GetUtcNow();
        File.WriteAllText(NoticeFile, JsonSerializer.Serialize(new
        {
            id, choice, goesAt = now.AddSeconds(goesInSec), limitAt = now.AddHours(1), writtenAt = now
        }));
    }

    private JsonElement Answer() => JsonDocument.Parse(File.ReadAllText(AnswerFile)).RootElement.Clone();

    private void Look() => _time.Advance(UpdateNotice.LookEvery);

    [Fact]
    public void WithoutAPage_TheNoticeIsNotAcknowledged()
    {
        Write("n1");
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.False(File.Exists(AnswerFile));
        Assert.Empty(_told);
    }

    [Fact]
    public void ANoticeIsShownAndAcknowledged_AndAHeartbeatSaysNothingNew()
    {
        _notice.PageAsks();
        Assert.Null(Assert.Single(_told).Notice);

        Write("n1");
        Look();
        Assert.Equal("n1", _told[^1].Notice!.Id);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromSeconds(59), _told[^1].Notice!.GoesAt);
        Assert.Equal("n1", Answer().GetProperty("id").GetString());
        Assert.False(Answer().TryGetProperty("press", out _));

        var goesAt = _told[^1].Notice!.GoesAt;
        File.WriteAllText(NoticeFile, JsonSerializer.Serialize(new
        {
            id = "n1", choice = (string?)null, goesAt, limitAt = _told[^1].Notice!.LimitAt, writtenAt = _time.GetUtcNow()
        }));
        Look();
        Assert.Equal(2, _told.Count);
    }

    [Theory]
    [InlineData("now")]
    [InlineData("delay")]
    [InlineData("wait")]
    public void AChoiceIsWrittenForItsNotice_AndEachPressIsANewOne(string choice)
    {
        Write("n1");
        _notice.PageAsks();

        _notice.Answer("n1", choice);
        var first = Answer();
        _notice.Answer("n1", choice);

        Assert.Equal("n1", first.GetProperty("id").GetString());
        Assert.Equal(choice, first.GetProperty("choice").GetString());
        Assert.NotEqual(first.GetProperty("press").GetString(), Answer().GetProperty("press").GetString());
    }

    [Theory]
    [InlineData("an-earlier-one", "now")]
    [InlineData("n1", "never")]
    [InlineData(null, "now")]
    public void AChoiceForAnotherNotice_OrAnUnknownOne_IsNotWritten_AndThePageIsToldWhatIsThere(string? id, string choice)
    {
        Write("n1");
        _notice.PageAsks();
        var told = _told.Count;

        _notice.Answer(id, choice);

        Assert.False(Answer().TryGetProperty("choice", out _));
        Assert.Equal(told + 1, _told.Count);
        Assert.Equal("n1", _told[^1].Notice!.Id);
    }

    [Fact]
    public void AChoiceThatCannotBeWritten_IsSaid()
    {
        Write("n1");
        _notice.PageAsks();
        File.Delete(AnswerFile);
        Directory.CreateDirectory(AnswerFile);

        _notice.Answer("n1", "delay");

        Assert.True(_told[^1].NotSaved);
        Assert.Equal("n1", _told[^1].Notice!.Id);
    }

    [Fact]
    public void AWithdrawnNoticeTakesTheWarningAway()
    {
        Write("n1");
        _notice.PageAsks();
        File.Delete(NoticeFile);
        Look();
        Assert.Null(_told[^1].Notice);
    }

    [Fact]
    public void ANoticeNobodyRewrites_IsTakenAway_AndANewWindowNeverShowsIt()
    {
        Write("n1");
        _notice.PageAsks();
        _time.Advance(UpdateNotice.StaleAfter);
        Assert.NotNull(_told[^1].Notice);
        Look();
        Assert.Null(_told[^1].Notice);

        File.Delete(AnswerFile);
        using var next = new UpdateNotice(_dir.Path, _time);
        UpdateNotice.Pending? shown = null;
        next.Changed += (n, _) => shown = n;
        next.PageAsks();
        Assert.Null(shown);
        Assert.False(File.Exists(AnswerFile));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"id\":\"n1\",\"goesAt\":\"2027-")]
    [InlineData("[]")]
    [InlineData("{\"id\":7}")]
    public void HalfANotice_KeepsTheWarning_UntilItIsStale(string half)
    {
        Write("n1");
        _notice.PageAsks();
        File.WriteAllText(NoticeFile, half);
        Look();
        Assert.Equal("n1", _told[^1].Notice!.Id);
        _time.Advance(UpdateNotice.StaleAfter);
        Assert.Null(_told[^1].Notice);
    }

    [Fact]
    public async Task ThePageAsksAndAnswersThroughTheHandler()
    {
        Write("n1", "delay", 900);
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var service = new UpdateService(new NoEngine(), () => false, (_, _) => { }, _time, enabled: false);
        using var handler = new UpdateHandler(sender, service, _notice);
        var on = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register(on.Add);

        await on["update:notice:get"](default);
        var said = transport.Last("update:notice");
        Assert.Equal("n1", said.GetProperty("id").GetString());
        Assert.Equal("delay", said.GetProperty("choice").GetString());
        Assert.Equal(_time.GetUtcNow().AddSeconds(900), said.GetProperty("goesAt").GetDateTimeOffset());

        await on["update:notice:answer"](JsonDocument.Parse("""{"id":"n1","choice":"wait"}""").RootElement);
        Assert.Equal("wait", Answer().GetProperty("choice").GetString());

        File.Delete(NoticeFile);
        Look();
        Assert.Equal(JsonValueKind.Null, transport.Last("update:notice").GetProperty("id").ValueKind);
    }

    private sealed class NoEngine : IUpdateEngine
    {
        public bool IsInstalled => false;
        public string CurrentVersion => "1.0.0";
        public Task<UpdateOffer?> CheckAsync(CancellationToken ct) => Task.FromResult<UpdateOffer?>(null);
        public Task DownloadAsync(UpdateOffer offer, Action<int> progress, CancellationToken ct) => Task.CompletedTask;
        public void ApplyAndRestart(UpdateOffer offer) { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public JsonElement Last(string type) => _messages.Select(m => JsonDocument.Parse(m).RootElement)
            .Last(m => m.GetProperty("type").GetString() == type).GetProperty("payload");
    }
}
