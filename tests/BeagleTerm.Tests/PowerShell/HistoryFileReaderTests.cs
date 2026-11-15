using System.Text;
using BeagleTerm.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// <c>ps.getHistory</c> used to read the WHOLE PSReadLine history file — 1.2 MB / 23k lines on a
/// long-lived machine — to return its last 500 entries, and the frontend asked for it after every
/// command. The reader now reads the file's tail and caches by (length, mtime); these pin that the
/// answer is unchanged and that the cost no longer scales with the file.
/// </summary>
public class HistoryFileReaderTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"beagle-histread-{Guid.NewGuid():N}.txt");

    public void Dispose() { try { File.Delete(_file); } catch { } }

    /// <summary>The original whole-file parse, kept here as the oracle.</summary>
    private static List<string> FullParse(string path, int max)
    {
        var entries = new List<string>();
        var continuation = new StringBuilder();
        foreach (var line in File.ReadAllLines(path))
        {
            if (line.EndsWith('`'))
            {
                continuation.Append(line[..^1]).Append('\n');
                continue;
            }
            continuation.Append(line);
            if (continuation.Length > 0 && !string.IsNullOrWhiteSpace(continuation.ToString()))
                entries.Add(continuation.ToString());
            continuation.Clear();
        }
        if (continuation.Length > 0) entries.Add(continuation.ToString());
        return entries.TakeLast(max).ToList();
    }

    private void WriteHistory(int entries, string newline, bool bom = false)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < entries; i++)
        {
            if (i % 7 == 3)
                sb.Append($"foreach ($x in 1..{i}) {{`{newline}  Write-Output \"é{i}\"`{newline}}}{newline}");
            else if (i % 11 == 5)
                sb.Append(newline); // blank line: skipped
            else
                sb.Append($"Get-ChildItem C:\\dir{i} -Filter *.{i % 5}{newline}");
        }
        File.WriteAllText(_file, sb.ToString(), new UTF8Encoding(bom));
    }

    [Theory]
    [InlineData("\n", false)]
    [InlineData("\r\n", false)]
    [InlineData("\r\n", true)]
    public void TailRead_MatchesTheWholeFileParse_AcrossChunkBoundaries(string newline, bool bom)
    {
        WriteHistory(400, newline, bom);

        foreach (var chunk in new[] { 16, 37, 64, 1000, 1 << 16 })
        foreach (var max in new[] { 1, 2, 5, 50, 399, 400, 1000 })
        {
            var tail = HistoryFileReader.ReadTail(_file, max, chunk, out _);
            Assert.Equal(FullParse(_file, max), tail);
        }
    }

    [Fact]
    public void TailRead_ReadsOnlyTheTailOfALargeFile()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 23_000; i++)
            sb.Append($"Get-ChildItem -Path C:\\src\\project-{i % 97}\\module -Recurse | Select-Object -First {i % 13}\n");
        File.WriteAllText(_file, sb.ToString());
        var length = new FileInfo(_file).Length;

        var entries = HistoryFileReader.ReadTail(_file, 500, HistoryFileReader.DefaultChunkBytes, out var bytesRead);

        Assert.Equal(500, entries.Count);
        Assert.Equal(FullParse(_file, 500), entries);
        Assert.True(bytesRead < length / 4,
            $"read {bytesRead} of {length} bytes to return 500 entries; the read must not scale with the file");
    }

    // A tail with no line break (one enormous pasted entry, or not a history file at all) used to
    // grow the window until it held the whole file.
    [Fact]
    public void TailRead_NewlineLessTail_StopsAtTheWindowCap()
    {
        File.WriteAllText(_file, "Get-Date\n" + new string('a', 1_000_000));

        var entries = HistoryFileReader.ReadTail(_file, 500, 1024, out var bytesRead, maxWindowBytes: 64 * 1024);

        Assert.True(bytesRead <= 64 * 1024, $"read {bytesRead} bytes; the window cap is 65536");
        Assert.Empty(entries);
    }

    [Fact]
    public void TailRead_FewHugeEntries_ReturnsTheWholeOnesWithinTheCap()
    {
        var huge = new string('b', 20_000);
        var sb = new StringBuilder();
        for (var i = 0; i < 200; i++) sb.Append("Get-Item ").Append(i).Append('\n');
        for (var i = 0; i < 10; i++) sb.Append(huge).Append(i).Append('\n');
        File.WriteAllText(_file, sb.ToString());

        var entries = HistoryFileReader.ReadTail(_file, 500, 1024, out var bytesRead, maxWindowBytes: 64 * 1024);

        Assert.True(bytesRead <= 64 * 1024, $"read {bytesRead} bytes; the window cap is 65536");
        Assert.NotEmpty(entries);
        Assert.Equal(huge + "9", entries[^1]);
        // Every entry returned is whole: it is a suffix of the oracle, in order.
        var oracle = FullParse(_file, 500);
        Assert.Equal(oracle.TakeLast(entries.Count), entries);
    }

    [Fact]
    public void ReadHistoryFile_ServesAnUnchangedFileFromCache_AndSeesAnAppend()
    {
        WriteHistory(50, "\n");

        var first = PowerShellHost.ReadHistoryFile(maxEntries: 20, historyFilePath: _file);
        var second = PowerShellHost.ReadHistoryFile(maxEntries: 20, historyFilePath: _file);
        Assert.Same(first, second);

        PowerShellHost.AppendToHistoryFile("Get-Date", _file);
        var third = PowerShellHost.ReadHistoryFile(maxEntries: 20, historyFilePath: _file);
        Assert.Equal("Get-Date", third[^1]);
        Assert.Equal(20, third.Count);
    }

    [Fact]
    public void ReadHistoryFile_MissingFile_IsEmpty()
        => Assert.Empty(PowerShellHost.ReadHistoryFile(historyFilePath: _file));
}
