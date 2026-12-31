using System.Diagnostics;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// What a window waits for when it opens a chat of 100, 1,000 and 10,000 messages: the newest page of its record, against the whole
/// record, which it read before there were pages; and the counts of all that is older. Reported, never asserted — run it explicitly:
/// <c>tman testf "FullyQualifiedName~ChatRecordReadProbe"</c> with a detailed console logger.
/// </summary>
[Trait("Category", "Perf")]
public sealed class ChatRecordReadProbe(ITestOutputHelper output)
{
    [Theory]
    [InlineData(100)]
    [InlineData(1_000)]
    [InlineData(10_000)]
    public async Task OpeningAChat(int messages)
    {
        using var temp = TestTempDir.Create("chat-probe");
        await using var store = new TranscriptStore(temp.File("t"));
        var record = ChatRecord.OfClaude(store, "c");
        record.Begin(new TranscriptHeader());
        // A prompt and its answer, 2 KB together with the call between them: a chat that writes code has about that.
        var text = new string('a', 1_600);
        for (var n = 0; n < messages / 2; n++)
        {
            await record.RoomAsync(CancellationToken.None);
            record.AppendOutput(ClaudeTerminalToChat.PromptLine($"prompt {n}", DateTimeOffset.UtcNow), null);
            record.AppendOutput(ChatStamp.New(TimeProvider.System).Line(), null);
            record.AppendOutput(Encoding.UTF8.GetBytes($$$"""{"type":"assistant","message":{"id":"m{{{n}}}","role":"assistant","content":[{"type":"text","text":"{{{text}}}"}]}}""" + "\n"), null);
        }
        await store.FlushAsync();

        ChatPage page = null!;
        var newest = await MedianAsync(async () => page = (await record.ReadPageAsync(null, CancellationToken.None))!);
        var whole = await MedianAsync(() => record.ReadAsync(CancellationToken.None, includeArchive: true));
        var totals = page.Before is { } before ? await MedianAsync(() => record.ReadTotalsAsync(before, CancellationToken.None)) : 0;
        output.WriteLine($"{messages} messages: newest page {newest:F1} ms ({page.Lines.Sum(l => (long)l.Length) / 1024} KB), "
            + $"whole record {whole:F1} ms, counts of the older part {totals:F1} ms");
    }

    private static async Task<double> MedianAsync(Func<Task> read)
    {
        var took = new List<double>();
        for (var i = 0; i < 9; i++)
        {
            var watch = Stopwatch.StartNew();
            await read();
            took.Add(watch.Elapsed.TotalMilliseconds);
        }
        return took.Order().ElementAt(took.Count / 2);
    }
}
