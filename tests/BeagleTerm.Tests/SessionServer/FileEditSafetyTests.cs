using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

// Same namespace as FileRpcHandlerTests: in the fast gate (see the note there).
namespace BeagleTerm.Tests.RpcValidation;

/// <summary>
/// The three ways the editor's save could destroy work, each pinned at the daemon:
/// <list type="bullet">
/// <item>B03 — a relative path re-resolved against a cwd that had moved on saved over a DIFFERENT
/// file. <c>file.read</c> now answers the absolute path it resolved; a save addressed by it lands
/// on the file that was opened whatever the session's cwd is.</item>
/// <item>B04 — a stale buffer silently replaced another actor's newer content. <c>file.read</c>
/// answers a version; <c>file.write</c> with <c>expectedVersion</c> replaces only that version,
/// atomically with respect to competing writes, and otherwise answers a typed conflict.</item>
/// <item>B09 — every file was decoded and re-encoded as UTF-8. BOM'd UTF-8, UTF-16LE/BE and the
/// newline convention now round-trip byte for byte; binary and undecodable content is refused as
/// read-only.</item>
/// </list>
/// </summary>
public sealed class FileEditSafetyTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"beagle-file-edit-{Guid.NewGuid():N}");

    public FileEditSafetyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // --- B03: identity is resolved once ------------------------------------------------------

    [Fact]
    public async Task RelativeRead_AnswersTheAbsolutePath_AndASaveByItIgnoresALaterCwd()
    {
        var a = Directory.CreateDirectory(Path.Combine(_root, "a")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(_root, "b")).FullName;
        await File.WriteAllTextAsync(Path.Combine(a, "same.txt"), "a-original");
        await File.WriteAllTextAsync(Path.Combine(b, "same.txt"), "b-untouched");

        var read = await ResultAsync("file.read", new { path = "same.txt", cwd = a });
        var pinned = read.GetProperty("path").GetString()!;
        Assert.Equal(Path.Combine(a, "same.txt"), pinned);

        // The session has since `cd`ed to b. The editor saves by the pinned path.
        var write = await ResultAsync("file.write", new
        {
            path = pinned, cwd = b, content = "edited",
            expectedVersion = read.GetProperty("version").GetString(),
        });

        Assert.True(write.GetProperty("success").GetBoolean());
        Assert.Equal("edited", await File.ReadAllTextAsync(Path.Combine(a, "same.txt")));
        Assert.Equal("b-untouched", await File.ReadAllTextAsync(Path.Combine(b, "same.txt")));
    }

    [Fact]
    public async Task NewFileRead_IsPinnedAndVersionedAsAbsent()
    {
        var read = await ResultAsync("file.read", new { path = "fresh.txt", cwd = _root });

        Assert.True(read.GetProperty("isNew").GetBoolean());
        Assert.Equal(Path.Combine(_root, "fresh.txt"), read.GetProperty("path").GetString());
        Assert.Equal(FileVersions.Absent, read.GetProperty("version").GetString());
        Assert.True(read.GetProperty("editable").GetBoolean());
    }

    // --- B04: external-change protection ------------------------------------------------------

    [Fact]
    public async Task StaleSave_AfterAnAgentWrite_ConflictsAndKeepsTheAgentsWork()
    {
        var path = Path.Combine(_root, "work.txt");
        await File.WriteAllTextAsync(path, "baseline");
        var version = (await ResultAsync("file.read", new { path })).GetProperty("version").GetString();

        await File.WriteAllTextAsync(path, "external-agent-work");

        var write = await ResultAsync("file.write", new { path, content = "stale-editor-buffer", expectedVersion = version });

        Assert.False(write.GetProperty("success").GetBoolean());
        Assert.Equal(FileConflictReasons.Modified, write.GetProperty("conflict").GetProperty("reason").GetString());
        Assert.StartsWith("sha256:", write.GetProperty("conflict").GetProperty("currentVersion").GetString());
        Assert.Equal("external-agent-work", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task TwoEditors_OnTheSameVersion_OnlyTheFirstSaveLands()
    {
        var path = Path.Combine(_root, "shared.txt");
        await File.WriteAllTextAsync(path, "v0");
        var v0 = (await ResultAsync("file.read", new { path })).GetProperty("version").GetString();

        var first = await ResultAsync("file.write", new { path, content = "editor-1", expectedVersion = v0 });
        var second = await ResultAsync("file.write", new { path, content = "editor-2", expectedVersion = v0 });

        Assert.True(first.GetProperty("success").GetBoolean());
        Assert.Equal(FileConflictReasons.Modified, second.GetProperty("conflict").GetProperty("reason").GetString());
        // The conflict names the version the first save produced, which a reload then reads.
        Assert.Equal(first.GetProperty("version").GetString(),
            second.GetProperty("conflict").GetProperty("currentVersion").GetString());
        Assert.Equal("editor-1", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ConcurrentSaves_OnTheSameVersion_AreSerialized_ExactlyOneWins()
    {
        var path = Path.Combine(_root, "race.txt");
        await File.WriteAllTextAsync(path, "v0");
        var v0 = (await ResultAsync("file.read", new { path })).GetProperty("version").GetString();

        // The first save is held INSIDE its check-and-replace; the second must wait for it rather
        // than pass its own check against the same, not-yet-replaced v0.
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handler = new FileRpcHandler
        {
            BeforeWriteForTest = async _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    holding.TrySetResult();
                    await release.Task.WaitAsync(Bound);
                }
            },
        };

        var first = DispatchAsync("file.write", new { path, content = "first", expectedVersion = v0 }, handler);
        await holding.Task.WaitAsync(Bound);
        var second = DispatchAsync("file.write", new { path, content = "second", expectedVersion = v0 }, handler);
        await Task.Delay(100);
        Assert.False(second.IsCompleted, "a competing save must wait for the one in progress");

        release.TrySetResult();
        var r1 = (await first.WaitAsync(Bound)).GetProperty("result");
        var r2 = (await second.WaitAsync(Bound)).GetProperty("result");

        Assert.True(r1.GetProperty("success").GetBoolean());
        Assert.True(r2.TryGetProperty("conflict", out _));
        Assert.Equal("first", await File.ReadAllTextAsync(path));
        Assert.False(FileWriteLocks.IsTracked(path), "the per-path gate must not outlive its writers");
    }

    [Fact]
    public async Task AWriteOutsideTheDaemon_InTheReplaceWindow_IsCaughtByTheReverify()
    {
        var path = Path.Combine(_root, "window.txt");
        await File.WriteAllTextAsync(path, "v0");
        var v0 = (await ResultAsync("file.read", new { path })).GetProperty("version").GetString();

        // An agent's shell writes AFTER the first check passed and the temp file was written —
        // the lock cannot hold it off; the check immediately before the rename must see it.
        var handler = new FileRpcHandler
        {
            BeforeReplaceForTest = p => File.WriteAllTextAsync(p, "agent-in-the-window"),
        };
        var write = (await DispatchAsync("file.write", new { path, content = "editor", expectedVersion = v0 }, handler))
            .GetProperty("result");

        Assert.Equal(FileConflictReasons.Modified, write.GetProperty("conflict").GetProperty("reason").GetString());
        Assert.Equal("agent-in-the-window", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public async Task SaveOfAFileDeletedSinceOpen_ConflictsAsDeleted_AndDoesNotRecreateIt()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "gone")).FullName;
        var path = Path.Combine(dir, "doomed.txt");
        await File.WriteAllTextAsync(path, "v0");
        var v0 = (await ResultAsync("file.read", new { path })).GetProperty("version").GetString();
        Directory.Delete(dir, recursive: true);

        var write = await ResultAsync("file.write", new { path, content = "draft", expectedVersion = v0 });

        Assert.Equal(FileConflictReasons.Deleted, write.GetProperty("conflict").GetProperty("reason").GetString());
        Assert.Equal(FileVersions.Absent, write.GetProperty("conflict").GetProperty("currentVersion").GetString());
        Assert.False(Directory.Exists(dir), "a conflicted save must not create the deleted file's directory");
    }

    [Fact]
    public async Task CreateExpectingAbsent_WhenSomethingAppeared_ConflictsAsExists()
    {
        var path = Path.Combine(_root, "save-as.txt");
        await File.WriteAllTextAsync(path, "someone else's");

        var write = await ResultAsync("file.write", new { path, content = "mine", expectedVersion = FileVersions.Absent });

        Assert.Equal(FileConflictReasons.Exists, write.GetProperty("conflict").GetProperty("reason").GetString());
        Assert.Equal("someone else's", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ExplicitOverwrite_WithoutAnExpectedVersion_StillReplaces()
    {
        var path = Path.Combine(_root, "overwrite.txt");
        await File.WriteAllTextAsync(path, "theirs");

        var write = await ResultAsync("file.write", new { path, content = "mine" });

        Assert.True(write.GetProperty("success").GetBoolean());
        Assert.Equal("mine", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task SaveAnswersTheVersionTheNextReadReports()
    {
        var path = Path.Combine(_root, "chain.txt");
        var write = await ResultAsync("file.write", new { path, content = "one", expectedVersion = FileVersions.Absent });
        var read = await ResultAsync("file.read", new { path });

        Assert.Equal(read.GetProperty("version").GetString(), write.GetProperty("version").GetString());

        // So save → save chains without a re-read.
        var again = await ResultAsync("file.write", new { path, content = "two", expectedVersion = write.GetProperty("version").GetString() });
        Assert.True(again.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task ATruncatedPreview_HasNoVersionAndIsNotEditable()
    {
        var path = Path.Combine(_root, "big.txt");
        await File.WriteAllTextAsync(path, new string('x', 1000));

        var read = await ResultAsync("file.read", new { path, maxBytes = 10 });

        Assert.True(read.GetProperty("truncated").GetBoolean());
        Assert.False(read.TryGetProperty("version", out _), "a prefix must never carry a version to save against");
        Assert.False(read.GetProperty("editable").GetBoolean());
    }

    // --- B09: representation round-trips ------------------------------------------------------

    public static TheoryData<string, byte[]> RoundTripFiles() => new()
    {
        { FileTextEncodings.Utf8, Encoding.UTF8.GetBytes("plain ascii\nline two\n") },
        { FileTextEncodings.Utf8, Encoding.UTF8.GetBytes("non-ascii: héllo — ✓ 日本\r\nsecond\r\n") },
        { FileTextEncodings.Utf8Bom, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("bom'd ✓\r\nwindows\r\n")] },
        { FileTextEncodings.Utf16Le, [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("Write-Host 'héllo ✓'\r\n$x = 1\r\n")] },
        { FileTextEncodings.Utf16Be, [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("big endian 日本\nunix\n")] },
        { FileTextEncodings.Utf8, Encoding.UTF8.GetBytes("no trailing newline") },
    };

    [Theory]
    [MemberData(nameof(RoundTripFiles))]
    public async Task ReadThenSaveUnchanged_IsByteIdentical(string expectedEncoding, byte[] original)
    {
        var path = Path.Combine(_root, $"rt-{Guid.NewGuid():N}.txt");
        await File.WriteAllBytesAsync(path, original);

        var read = await ResultAsync("file.read", new { path });
        Assert.True(read.GetProperty("editable").GetBoolean());
        Assert.Equal(expectedEncoding, read.GetProperty("textEncoding").GetString());

        // CodeMirror hands back LF whatever the file had; the save reapplies the convention.
        var buffer = read.GetProperty("content").GetString()!.Replace("\r\n", "\n");
        var write = await ResultAsync("file.write", new
        {
            path, content = buffer,
            expectedVersion = read.GetProperty("version").GetString(),
            textEncoding = read.GetProperty("textEncoding").GetString(),
            newline = read.GetProperty("newline").GetString(),
        });

        Assert.True(write.GetProperty("success").GetBoolean());
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Utf16Le_IsDecodedAsText_NotAsUtf8Garbage()
    {
        var path = Path.Combine(_root, "script.ps1");
        await File.WriteAllBytesAsync(path, [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("héllo")]);

        var read = await ResultAsync("file.read", new { path });

        Assert.Equal("héllo", read.GetProperty("content").GetString());
        Assert.Equal(FileTextEncodings.Utf16Le, read.GetProperty("textEncoding").GetString());
    }

    [Fact]
    public async Task EditedUtf16Crlf_IsSavedAsUtf16Crlf()
    {
        var path = Path.Combine(_root, "edit.ps1");
        await File.WriteAllBytesAsync(path, [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("a\r\nb\r\n")]);
        var read = await ResultAsync("file.read", new { path });
        Assert.Equal(FileNewlines.Crlf, read.GetProperty("newline").GetString());

        await ResultAsync("file.write", new
        {
            path, content = "a\nb\nc ✓\n", expectedVersion = read.GetProperty("version").GetString(),
            textEncoding = FileTextEncodings.Utf16Le, newline = FileNewlines.Crlf,
        });

        Assert.Equal([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("a\r\nb\r\nc ✓\r\n")], await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task MixedNewlines_AreReported_WithTheMajorityConvention()
    {
        var path = Path.Combine(_root, "mixed.txt");
        await File.WriteAllTextAsync(path, "a\r\nb\r\nc\nd\r\n");

        var read = await ResultAsync("file.read", new { path });

        Assert.True(read.GetProperty("mixedNewlines").GetBoolean());
        Assert.Equal(FileNewlines.Crlf, read.GetProperty("newline").GetString());
    }

    public static TheoryData<string, byte[], string> UnsupportedFiles() => new()
    {
        { "binary (NUL bytes)", [0x7F, 0x45, 0x4C, 0x46, 0x02, 0x01, 0x00, 0x00, 0x00, 0xFF], "binary" },
        { "BOM-less UTF-16", Encoding.Unicode.GetBytes("hello"), "binary" },
        { "invalid UTF-8 (Latin-1)", [0x63, 0x61, 0x66, 0xE9, 0x0A], "not valid UTF-8" },
        { "UTF-32LE", [0xFF, 0xFE, 0x00, 0x00, 0x41, 0x00, 0x00, 0x00], "UTF-32" },
        { "odd-length UTF-16", [0xFF, 0xFE, 0x41, 0x00, 0x42], "UTF-16" },
    };

    [Theory]
    [MemberData(nameof(UnsupportedFiles))]
    public async Task UnsupportedContent_IsRefusedAsReadOnly(string _, byte[] bytes, string reasonMentions)
    {
        var path = Path.Combine(_root, $"u-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(path, bytes);

        var read = await ResultAsync("file.read", new { path });

        Assert.False(read.GetProperty("editable").GetBoolean());
        Assert.Contains(reasonMentions, read.GetProperty("unsupportedReason").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task UnknownTextEncoding_OnWrite_IsRejected_AndNothingIsWritten()
    {
        var path = Path.Combine(_root, "latin1.txt");

        var response = await DispatchAsync("file.write", new { path, content = "x", textEncoding = "latin-1" });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task UploadPath_Base64_IsUnaffectedByTextOptions()
    {
        var path = Path.Combine(_root, "blob.bin");
        byte[] bytes = [0x00, 0x01, 0xFF, 0x0D, 0x0A];

        var write = await ResultAsync("file.write", new
        {
            path, content = Convert.ToBase64String(bytes), encoding = "base64", newline = FileNewlines.Lf,
        });

        Assert.True(write.GetProperty("success").GetBoolean());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    // --- helpers ------------------------------------------------------------------------------

    private static async Task<JsonElement> ResultAsync(string method, object parameters)
    {
        var response = await DispatchAsync(method, parameters);
        Assert.False(response.TryGetProperty("error", out _), response.GetRawText());
        return response.GetProperty("result");
    }

    private static async Task<JsonElement> DispatchAsync(string method, object parameters,
        FileRpcHandler? handler = null)
    {
        handler ??= new FileRpcHandler();
        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);

        var requestJson = $$"""
            {"jsonrpc":"2.0","id":1,"method":{{JsonSerializer.Serialize(method)}},"params":{{JsonSerializer.Serialize(parameters)}}}
            """;
        var request = JsonRpcProtocol.TryParseRequest(requestJson)!;

        await handler.HandleAsync(method, client, request, CancellationToken.None);

        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }
}
