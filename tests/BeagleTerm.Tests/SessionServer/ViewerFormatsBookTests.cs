using System.Text;
using System.Text.Json;
using BeagleTerm.Formatting;
using BeagleTerm.SessionServer;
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
        Assert.True(book.Put("a", Kolkata, used: true, Here, out _));
        Assert.True(book.Put("b", Berlin, used: false, Here, out var changed));
        Assert.False(changed);
        Assert.Equal(Kolkata, book.Now.Formats);

        book.Put("b", Berlin, used: true, Here, out changed);
        Assert.True(changed);
        Assert.Equal(Berlin, book.Now.Formats);
    }

    [Fact]
    public void ASettingChangedInTheWindowThatCounts_CountsAtOnce()
    {
        var book = Book();
        book.Put("a", Kolkata, used: true, Here, out _);
        book.Put("a", Kolkata with { HourCycle = "h23" }, used: false, Here, out var changed);
        Assert.True(changed);
        Assert.Equal("h23", book.Now.Formats.HourCycle);
    }

    [Fact]
    public void WhenTheCountingWindowLeaves_AnotherTakesOver_AndTheLastOneStaysAsStale()
    {
        var book = Book();
        book.Put("b", Berlin, used: true, Here, out _);
        book.Put("a", Kolkata, used: true, Here, out _);

        Assert.True(book.Forget("a"));
        Assert.Equal((Berlin, "window"), (book.Now.Formats, book.Now.Source));

        Assert.True(book.Forget("b"));
        Assert.Equal((Berlin, "stale"), (book.Now.Formats, book.Now.Source));
        Assert.False(book.Forget("b"));
    }

    /// <summary>arrive-late: the unprotected variant keeps it, and the host then writes in a gone window's zone for good.</summary>
    [Fact]
    public void AReportHandledAfterItsWindowLeft_IsRefused()
    {
        var book = Book();
        book.Put("a", Berlin, used: true, Here, out _);
        book.Forget("b");

        Assert.False(book.Put("b", Kolkata, used: true, Gone, out var changed));
        Assert.False(changed);
        Assert.Equal(Berlin, book.Now.Formats);
    }

    [Fact]
    public void ARestart_RemembersTheLastOneAsStale()
    {
        Book().Put("a", Kolkata, used: true, Here, out _);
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
            new { window = true, locale = "en-IN", timeZone = "Asia/Kolkata", hourCycle = "h12", firstDay = 7, used = true });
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
            new { locale = "en-IN", timeZone = "Asia/Kolkata", hourCycle = "h12", firstDay = 7, used = true });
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
            new { window = true, locale, timeZone = zone, hourCycle = cycle, firstDay = first, used = true })).GetProperty("error");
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
}
