using System.Text;
using System.Text.Json;
using BeagleTerm.Formatting;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>Whose formats a host writes in (statewalk model viewer-formats), and what <c>formats.*</c> accepts.</summary>
public sealed class ViewerFormatsBookTests : IDisposable
{
    private static readonly ViewerFormats Kolkata = new("en-IN", "Asia/Kolkata", "h12", 7);
    private static readonly ViewerFormats Berlin = new("de-DE", "Europe/Berlin", "h23", 1);
    private static readonly Func<bool> Here = () => false, Gone = () => true;

    private readonly string _dir = Directory.CreateTempSubdirectory("viewer-formats-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
    private string File_ => Path.Combine(_dir, "viewer-formats.json");
    private ViewerFormatsBook Book() => new(File_, _time);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void NobodyEver_IsTheHostsOwn()
    {
        var now = Book().Now;
        Assert.Equal("host", now.Source);
        Assert.Null(now.At);
        Assert.Equal(ViewerFormats.Host(), now.Formats);
    }

    [Fact]
    public void OfSeveralWindows_TheLastUsedCounts_NotTheLastToReport()
    {
        var book = Book();
        Assert.True(book.Put("a", Kolkata, TimeSpan.Zero, 0, Here, out _));
        Assert.True(book.Put("b", Berlin, null, 0, Here, out var changed));
        Assert.False(changed);
        Assert.Equal(Kolkata, book.Now.Formats);

        _time.Advance(TimeSpan.FromSeconds(1));
        book.Put("b", Berlin, TimeSpan.Zero, 0, Here, out changed);
        Assert.True(changed);
        Assert.Equal(Berlin, book.Now.Formats);
    }

    /// <summary>drop, return: without the time of its last use the window in use comes back behind one nobody looks at.</summary>
    [Fact]
    public void WindowsThatComeBack_KeepTheirPlace_WhateverTheOrder()
    {
        foreach (var inUseFirst in new[] { true, false })
        {
            var book = Book(); // a restarted host: nothing but the file
            if (inUseFirst) book.Put("a2", Kolkata, TimeSpan.FromMinutes(1), 1, Here, out _);
            book.Put("b2", Berlin, TimeSpan.FromHours(5), 1, Here, out _);
            if (!inUseFirst) book.Put("a2", Kolkata, TimeSpan.FromMinutes(1), 1, Here, out _);
            Assert.Equal(Kolkata, book.Now.Formats);
        }
    }

    [Fact]
    public void AnOlderReportHandledLater_ChangesNothing()
    {
        var book = Book();
        book.Put("a", Berlin, TimeSpan.Zero, 5, Here, out _);
        Assert.False(book.Put("a", Kolkata, TimeSpan.Zero, 4, Here, out _));
        Assert.Equal(Berlin, book.Now.Formats);
    }

    [Fact]
    public void ASettingChangedInTheWindowThatCounts_CountsAtOnce()
    {
        var book = Book();
        book.Put("b", Berlin, TimeSpan.FromMinutes(9), 1, Here, out _);
        book.Put("a", Kolkata, TimeSpan.Zero, 1, Here, out _);
        book.Put("a", Kolkata with { HourCycle = "h23" }, TimeSpan.FromMinutes(1), 2, Here, out var changed);
        Assert.True(changed);
        Assert.Equal("h23", book.Now.Formats.HourCycle);
    }

    [Fact]
    public void WhenTheCountingWindowLeaves_AnotherTakesOver()
    {
        var book = Book();
        book.Put("b", Berlin, TimeSpan.FromMinutes(3), 0, Here, out _);
        book.Put("a", Kolkata, TimeSpan.Zero, 0, Here, out _);

        Assert.True(book.Forget("a"));
        Assert.Equal((Berlin, "window"), (book.Now.Formats, book.Now.Source));
        Assert.False(book.Forget("a"));
    }

    [Theory]
    [InlineData("a", "b")]
    [InlineData("b", "a")]
    public void WhenEveryWindowLeaves_TheOneUsedLastIsRemembered_WhateverTheOrder(string first, string second)
    {
        var book = Book();
        book.Put("b", Berlin, TimeSpan.FromHours(5), 0, Here, out _);
        book.Put("a", Kolkata, TimeSpan.Zero, 0, Here, out _);
        book.Forget(first);
        book.Forget(second);

        foreach (var now in new[] { book.Now, Book().Now })
            Assert.Equal((Kolkata, "stale"), (now.Formats, now.Source));
    }

    [Fact]
    public void AStaleAnswerAfterACrash_IsAtMostAnHourBehindTheLastReport()
    {
        var book = Book();
        for (var hour = 0; hour < 30; hour++)
        {
            book.Put("a", Kolkata, TimeSpan.Zero, hour, Here, out _);
            _time.Advance(TimeSpan.FromMinutes(50));
        }
        Assert.InRange(_time.GetUtcNow() - Book().Now.At!.Value, TimeSpan.Zero, TimeSpan.FromHours(2));
    }

    /// <summary>arrive-late: the unprotected variant keeps it, and the host then writes in a gone window's zone for good.</summary>
    [Fact]
    public void AReportHandledAfterItsWindowLeft_IsRefused()
    {
        var book = Book();
        book.Put("a", Berlin, TimeSpan.Zero, 0, Here, out _);
        book.Forget("b");

        Assert.False(book.Put("b", Kolkata, TimeSpan.Zero, 0, Gone, out var changed));
        Assert.False(changed);
        Assert.Equal(Berlin, book.Now.Formats);
    }

    [Fact]
    public void ARestart_RemembersTheLastOneAsStale()
    {
        Book().Put("a", Kolkata, TimeSpan.Zero, 0, Here, out _);
        var after = Book().Now;
        Assert.Equal((Kolkata, "stale"), (after.Formats, after.Source));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"locale\":\"en-US\",\"timeZone\":\"Mars/Base\",\"hourCycle\":\"h12\",\"firstDay\":7}")]
    [InlineData("null")]
    public void AFileThatDoesNotHold_IsAsIfThereWereNone(string text)
    {
        File.WriteAllText(File_, text);
        Assert.Equal("host", Book().Now.Source);
    }

    // ------------------------------------------------------------------ RPC

    private static async Task<JsonElement> CallAsync(FormatsRpcHandler handler, ServerClient client, MemoryStream output, string method, object args)
    {
        var before = output.Length;
        await handler.HandleAsync(method, client, new JsonRpcRequest(1, method, JsonSerializer.SerializeToElement(args)), CancellationToken.None);
        var line = Encoding.UTF8.GetString(output.ToArray(), (int)before, (int)(output.Length - before)).Split('\n')[0];
        return JsonDocument.Parse(line).RootElement.Clone();
    }

    private static (ServerClient Client, MemoryStream Output) Peer()
    {
        var output = new MemoryStream();
        return (new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true }), output);
    }

    [Fact]
    public async Task AWindowReports_AndAnyoneCanAsk()
    {
        var handler = new FormatsRpcHandler(Book());
        var (window, wOut) = Peer();
        var (tool, tOut) = Peer();
        await using var _ = window;
        await using var __ = tool;

        var reply = await CallAsync(handler, window, wOut, "formats.report",
            new { window = true, locale = "en-IN", timeZone = "Asia/Kolkata", hourCycle = "h12", firstDay = 7, usedAgoMs = 0 });
        Assert.True(reply.GetProperty("result").GetProperty("kept").GetBoolean());

        var got = (await CallAsync(handler, tool, tOut, "formats.get", new { })).GetProperty("result");
        Assert.Equal("Asia/Kolkata", got.GetProperty("timeZone").GetString());
        Assert.Equal("window", got.GetProperty("source").GetString());
        Assert.EndsWith("Z", got.GetProperty("at").GetString());
    }

    [Fact]
    public async Task WhatIsNotAWindow_CannotReport()
    {
        var handler = new FormatsRpcHandler(Book());
        var (tool, output) = Peer();
        await using var _ = tool;
        var reply = await CallAsync(handler, tool, output, "formats.report",
            new { locale = "en-IN", timeZone = "Asia/Kolkata", hourCycle = "h12", firstDay = 7, usedAgoMs = 0 });
        Assert.Equal("not-window", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal("host", handler.Book.Now.Source);
    }

    [Theory]
    [InlineData("en US", "Asia/Kolkata", "h12", 7, "locale")]
    [InlineData("en-US", "Mars/Base", "h12", 7, "timeZone")]
    [InlineData("en-US", "../../etc/passwd", "h12", 7, "timeZone")]
    [InlineData("en-US", "Asia/Kolkata\n", "h12", 7, "timeZone")]
    [InlineData("en-US", "Asia/Kolkata", "h24", 7, "hourCycle")]
    [InlineData("en-US", "Asia/Kolkata", "h12", 0, "firstDay")]
    public async Task ABadField_IsNamedInTheRefusal_NeverItsValue(string locale, string zone, string cycle, int first, string field)
    {
        var handler = new FormatsRpcHandler(Book());
        var (window, output) = Peer();
        await using var _ = window;
        var error = (await CallAsync(handler, window, output, "formats.report",
            new { window = true, locale, timeZone = zone, hourCycle = cycle, firstDay = first, usedAgoMs = 0 })).GetProperty("error");
        Assert.Equal(field, error.GetProperty("data").GetProperty("field").GetString());
        Assert.DoesNotContain("Mars", error.GetRawText());
        Assert.DoesNotContain("passwd", error.GetRawText());
        Assert.Equal("host", handler.Book.Now.Source);
    }

    // ------------------------------------------------------------------ terminals

    [Fact]
    public void ATerminal_GetsTheUsersFormats_OverInheritedOnes_AndNoTzOrLang()
    {
        var env = new Dictionary<string, string> { ["BEAGLE_TIME_ZONE"] = "America/Chicago" };
        PtyEnvironment.SetViewerFormats(env, Kolkata);
        Assert.Equal(["BEAGLE_HOUR_CYCLE", "BEAGLE_LOCALE", "BEAGLE_TIME_ZONE"], env.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("en-IN", "Asia/Kolkata", "h12"), (env["BEAGLE_LOCALE"], env["BEAGLE_TIME_ZONE"], env["BEAGLE_HOUR_CYCLE"]));
    }

    // ------------------------------------------------------------------ a real connection

    /// <summary>The server's own clean-up forgets the window: the book by itself is only told that one is gone.</summary>
    [Fact]
    public async Task AWindowThatDisconnects_IsForgotten()
    {
        await using var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        await using var tool = await DaemonWireClient.ConnectAsync(server);
        await using (var window = await DaemonWireClient.ConnectAsync(server))
        {
            var reply = await window.RequestAsync("formats.report",
                new { window = true, locale = "en-IN", timeZone = "Asia/Kolkata", hourCycle = "h12", firstDay = 7, usedAgoMs = 0, seq = 1 });
            Assert.True(reply.GetProperty("result").GetProperty("kept").GetBoolean());
            Assert.Equal("window", await SourceAsync(tool));
        }
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (await SourceAsync(tool) != "stale")
        {
            Assert.True(DateTime.UtcNow < deadline, "the window that left still counts");
            await Task.Delay(20);
        }
    }

    private static async Task<string?> SourceAsync(DaemonWireClient client) =>
        (await client.RequestAsync("formats.get", new { })).GetProperty("result").GetProperty("source").GetString();
}
