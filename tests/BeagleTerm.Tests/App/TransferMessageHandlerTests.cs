using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for TransferMessageHandler: path validation, collision resolution,
/// filename extraction, host label sanitization, handler registration, and
/// download/upload of local files.
/// </summary>
public class TransferMessageHandlerTests
{
    // ---- PathContainsTraversal ----

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("/home/../../../etc/passwd")]
    [InlineData("foo/../../bar")]
    [InlineData("..")]
    [InlineData("foo/..")]
    [InlineData("C:\\Users\\..\\..\\Windows\\system32")]
    public void PathContainsTraversal_DetectsTraversal(string path)
    {
        Assert.True(TransferMessageHandler.PathContainsTraversal(path));
    }

    [Fact]
    public void PathContainsTraversal_DetectsNullByte()
    {
        Assert.True(TransferMessageHandler.PathContainsTraversal("file.txt\0.exe"));
    }

    [Theory]
    [InlineData("/home/user/file.txt")]
    [InlineData("C:\\Users\\user\\file.txt")]
    [InlineData("relative/path/file.txt")]
    [InlineData("file.txt")]
    [InlineData("/tmp/my..file.txt")]
    public void PathContainsTraversal_AllowsValidPaths(string path)
    {
        Assert.False(TransferMessageHandler.PathContainsTraversal(path));
    }

    // ---- ResolveCollision ----

    [Fact]
    public void ResolveCollision_NoConflict_ReturnsSamePath()
    {
        var path = Path.Combine(TestTemp.Root, $"beagle-test-{Guid.NewGuid():N}.txt");
        try
        {
            var result = TransferMessageHandler.ResolveCollision(path);
            Assert.Equal(path, result);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void ResolveCollision_WithConflict_AppendsSuffix()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"beagle-collision-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var original = Path.Combine(dir, "file.txt");
            File.WriteAllText(original, "exists");

            var result = TransferMessageHandler.ResolveCollision(original);
            Assert.NotEqual(original, result);
            Assert.Contains("file (1).txt", result);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ResolveCollision_MultipleConflicts_IncrementsCounter()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"beagle-collision-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var original = Path.Combine(dir, "data.csv");
            File.WriteAllText(original, "exists");
            File.WriteAllText(Path.Combine(dir, "data (1).csv"), "exists");

            var result = TransferMessageHandler.ResolveCollision(original);
            Assert.Contains("data (2).csv", result);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- GetRemoteFileName ----

    [Theory]
    [InlineData("/home/user/document.pdf", "document.pdf")]
    [InlineData("/tmp/file.txt", "file.txt")]
    [InlineData("file.txt", "file.txt")]
    [InlineData("/a/b/c/d.tar.gz", "d.tar.gz")]
    [InlineData("C:\\Users\\test\\file.doc", "file.doc")]
    public void GetRemoteFileName_ExtractsCorrectly(string remotePath, string expected)
    {
        Assert.Equal(expected, TransferMessageHandler.GetRemoteFileName(remotePath));
    }

    // ---- SanitizeHostLabel ----

    [Theory]
    [InlineData("localhost", "localhost")]
    [InlineData("user@host.com", "user@host.com")]
    public void SanitizeHostLabel_KeepsValidChars(string input, string expected)
    {
        Assert.Equal(expected, TransferMessageHandler.SanitizeHostLabel(input));
    }

    [Fact]
    public void SanitizeHostLabel_ReplacesInvalidFileNameChars()
    {
        // ':' is invalid on Windows but valid on Linux — test with a universally invalid char
        var invalid = Path.GetInvalidFileNameChars();
        if (invalid.Contains(':'))
        {
            Assert.Equal("WSL_Ubuntu", TransferMessageHandler.SanitizeHostLabel("WSL:Ubuntu"));
        }
        else
        {
            // On Linux ':' is a valid filename char, so it passes through
            Assert.Equal("WSL:Ubuntu", TransferMessageHandler.SanitizeHostLabel("WSL:Ubuntu"));
        }
    }

    // ---- Handler registration ----

    private readonly RecordingTransport _transport;
    private readonly MessageSender _sender;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes;

    public TransferMessageHandlerTests()
    {
        _transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        _sender = new MessageSender(_transport, jsonOptions);

        var context = new LocalFileContext();
        var handler = new TransferMessageHandler(_sender, _ => context);
        _routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => _routes[type] = h);
    }

    private Task Dispatch(string type, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var element = JsonDocument.Parse(json).RootElement;
        return _routes[type](element);
    }

    private List<(string Type, JsonElement Payload)> GetMessages()
    {
        var results = new List<(string, JsonElement)>();
        foreach (var raw in _transport.Messages)
        {
            var doc = JsonDocument.Parse(raw);
            var type = doc.RootElement.GetProperty("type").GetString()!;
            var payload = doc.RootElement.GetProperty("payload");
            results.Add((type, payload));
        }
        return results;
    }

    [Fact]
    public void AllTransferHandlers_Registered()
    {
        Assert.True(_routes.ContainsKey("transfer:download"));
        Assert.True(_routes.ContainsKey("transfer:upload"));
        Assert.True(_routes.ContainsKey("transfer:cancel"));
    }

    [Fact]
    public async Task Download_EmptyPath_ReturnsError()
    {
        await Dispatch("transfer:download", new { path = "", sessionId = (string?)null });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("transfer:error", msgs[0].Type);
        Assert.Contains("required", msgs[0].Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Download_TraversalPath_ReturnsError()
    {
        await Dispatch("transfer:download", new { path = "../../etc/passwd" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("transfer:error", msgs[0].Type);
        Assert.Contains("traversal", msgs[0].Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Download_NonexistentLocalFile_ReturnsError()
    {
        var fakePath = Path.Combine(Path.GetTempPath(), $"nonexistent-{Guid.NewGuid():N}.txt");
        await Dispatch("transfer:download", new { path = fakePath });
        var msgs = GetMessages();
        // Should get started then error (file not found)
        var errorMsgs = msgs.Where(m => m.Type == "transfer:error").ToList();
        Assert.Single(errorMsgs);
        Assert.Contains("not found", errorMsgs[0].Payload.GetProperty("error").GetString()!,
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 256)]
    [InlineData(true, 0)]
    [InlineData(true, 256)]
    public async Task SingleFileTransfer_PreservesEveryByte(bool upload, int length)
    {
        var root = Directory.CreateTempSubdirectory("beagle-binary-").FullName;
        try
        {
            var bytes = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
            var source = Path.Combine(root, "binary.bin");
            var destination = Path.Combine(root, "destination");
            await File.WriteAllBytesAsync(source, bytes);
            if (upload)
                await Dispatch("transfer:upload", new { localPath = source, remotePath = Path.Combine(destination, "renamed.bin") });
            else
                await Dispatch("transfer:download", new { path = source, localPath = destination });

            Assert.DoesNotContain(GetMessages(), m => m.Type == "transfer:error");
            var complete = Assert.Single(GetMessages(), m => m.Type == "transfer:complete");
            Assert.Equal(bytes.Length, complete.Payload.GetProperty("totalSize").GetInt64());
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(destination, upload ? "renamed.bin" : "binary.bin")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Download_LocalFile_Success()
    {
        var sourceDir = Path.Combine(Path.GetTempPath(), $"beagle-src-{Guid.NewGuid():N}");
        var destDir = Path.Combine(Path.GetTempPath(), $"beagle-dst-{Guid.NewGuid():N}");
        Directory.CreateDirectory(sourceDir);

        var sourceFile = Path.Combine(sourceDir, "test.txt");
        File.WriteAllText(sourceFile, "hello transfer");

        try
        {
            await Dispatch("transfer:download", new { path = sourceFile, localPath = destDir });
            var msgs = GetMessages();

            var started = msgs.FirstOrDefault(m => m.Type == "transfer:started");
            Assert.Equal("transfer:started", started.Type);
            Assert.Equal("test.txt", started.Payload.GetProperty("fileName").GetString());

            var complete = msgs.FirstOrDefault(m => m.Type == "transfer:complete");
            Assert.Equal("transfer:complete", complete.Type);
            Assert.Equal(1, complete.Payload.GetProperty("filesTransferred").GetInt32());

            var destFile = Path.Combine(destDir, "test.txt");
            Assert.True(File.Exists(destFile));
            Assert.Equal("hello transfer", File.ReadAllText(destFile));
        }
        finally
        {
            if (Directory.Exists(sourceDir)) Directory.Delete(sourceDir, recursive: true);
            if (Directory.Exists(destDir)) Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    public async Task Download_LargeFile_ArrivesInSlices_AndIsByteIdentical()
    {
        var root = Directory.CreateTempSubdirectory("beagle-dl-").FullName;
        try
        {
            var src = Path.Combine(root, "big.bin");
            var dest = Path.Combine(root, "out");
            var bytes = new byte[9 * 1024 * 1024 + 123];
            new Random(7).NextBytes(bytes);
            await File.WriteAllBytesAsync(src, bytes);

            await Dispatch("transfer:download", new { path = src, localPath = dest });

            var complete = Assert.Single(GetMessages(), m => m.Type == "transfer:complete");
            Assert.Equal(bytes.Length, complete.Payload.GetProperty("totalSize").GetInt64());
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(dest, "big.bin")));
            Assert.True(GetMessages().Count(m => m.Type == "transfer:progress") >= 3, "progress per slice");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task WriteUniqueLocalFile_ConcurrentWritersNeverShareAName()
    {
        var dir = Directory.CreateTempSubdirectory("beagle-unique-").FullName;
        try
        {
            var target = Path.Combine(dir, "same.bin");
            var payloads = Enumerable.Range(0, 24).Select(i => new byte[] { (byte)i, (byte)i, (byte)i }).ToArray();

            var written = await Task.WhenAll(payloads
                .Select(p => Task.Run(() => TransferMessageHandler.WriteUniqueLocalFileAsync(target, p, CancellationToken.None)))
                .ToArray()).WaitAsync(TestTimeouts.Hang);

            Assert.Equal(payloads.Length, written.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(payloads.Length, Directory.GetFiles(dir).Length);
            // Every payload survived intact in exactly one file: nothing was overwritten.
            var onDisk = Directory.GetFiles(dir).Select(f => File.ReadAllBytes(f)[0]).Order().ToArray();
            Assert.Equal(Enumerable.Range(0, 24).Select(i => (byte)i).ToArray(), onDisk);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task WriteUniqueLocalFile_ExistingFile_IsNeverOverwritten()
    {
        var dir = Directory.CreateTempSubdirectory("beagle-unique-").FullName;
        try
        {
            var target = Path.Combine(dir, "keep.txt");
            await File.WriteAllTextAsync(target, "original");

            var written = await TransferMessageHandler.WriteUniqueLocalFileAsync(target, [1, 2, 3], CancellationToken.None);

            Assert.NotEqual(target, written);
            Assert.Equal("original", await File.ReadAllTextAsync(target));
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(written));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleFileTransfer_WireContract_CompleteCarriesBothSpellings_AndStartedCarriesRetry(bool upload)
    {
        var root = Directory.CreateTempSubdirectory("beagle-wire-").FullName;
        try
        {
            var source = Path.Combine(root, "w.bin");
            var destination = Path.Combine(root, "dest");
            await File.WriteAllBytesAsync(source, new byte[100]);
            if (upload)
                await Dispatch("transfer:upload", new { localPath = source, remotePath = Path.Combine(destination, "w.bin"), sessionId = "s-1" });
            else
                await Dispatch("transfer:download", new { path = source, localPath = destination, sessionId = "s-1" });

            var started = Assert.Single(GetMessages(), m => m.Type == "transfer:started").Payload;
            Assert.Equal("w.bin", started.GetProperty("fileName").GetString());
            Assert.Equal("w.bin", started.GetProperty("filename").GetString());
            Assert.Equal(upload ? "upload" : "download", started.GetProperty("direction").GetString());
            var retry = started.GetProperty("retry");
            Assert.Equal(upload ? "transfer:upload" : "transfer:download", retry.GetProperty("type").GetString());
            var replay = retry.GetProperty("payload");
            Assert.Equal("s-1", replay.GetProperty("sessionId").GetString());
            Assert.Equal(upload ? source : source, replay.GetProperty(upload ? "localPath" : "path").GetString());
            Assert.Equal(upload ? Path.Combine(destination, "w.bin") : destination,
                replay.GetProperty(upload ? "remotePath" : "localPath").GetString());

            var complete = Assert.Single(GetMessages(), m => m.Type == "transfer:complete").Payload;
            Assert.Equal(100, complete.GetProperty("totalSize").GetInt64());
            Assert.Equal(100, complete.GetProperty("bytesTransferred").GetInt64());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Upload_EmptyPath_ReturnsError()
    {
        await Dispatch("transfer:upload", new { localPath = "" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("transfer:error", msgs[0].Type);
        Assert.Contains("required", msgs[0].Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Upload_TraversalPath_ReturnsError()
    {
        await Dispatch("transfer:upload", new { localPath = "../../etc/passwd" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("transfer:error", msgs[0].Type);
        Assert.Contains("traversal", msgs[0].Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Upload_NonexistentFile_ReturnsError()
    {
        var fakePath = Path.Combine(Path.GetTempPath(), $"nonexistent-{Guid.NewGuid():N}.txt");
        await Dispatch("transfer:upload", new { localPath = fakePath });
        var msgs = GetMessages();
        var errorMsgs = msgs.Where(m => m.Type == "transfer:error").ToList();
        Assert.Single(errorMsgs);
        Assert.Contains("not found", errorMsgs[0].Payload.GetProperty("error").GetString()!,
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A failure raised before <c>transfer:started</c> is still a transfer: it has an id, echoes
    /// the request's correlation id, names the file and direction, and says how to retry. It used
    /// to carry a null transfer id and nothing else, which the frontend's store (keyed on the id
    /// of a transfer it had seen start) dropped — "Uploading…" with no reason and no retry.
    /// </summary>
    [Fact]
    public async Task Upload_RefusedBeforeStarting_IsAnIdentifiedRetryableFailure()
    {
        var fakePath = Path.Combine(Path.GetTempPath(), $"nonexistent-{Guid.NewGuid():N}.txt");
        await Dispatch("transfer:upload", new { localPath = fakePath, sessionId = "s-1", correlationId = "corr-7" });

        var msgs = GetMessages();
        Assert.DoesNotContain(msgs, m => m.Type == "transfer:started");
        var error = Assert.Single(msgs, m => m.Type == "transfer:error").Payload;

        Assert.False(string.IsNullOrEmpty(error.GetProperty("transferId").GetString()));
        Assert.Equal("corr-7", error.GetProperty("correlationId").GetString());
        Assert.Equal(Path.GetFileName(fakePath), error.GetProperty("fileName").GetString());
        Assert.Equal("upload", error.GetProperty("direction").GetString());
        var retry = error.GetProperty("retry");
        Assert.Equal("transfer:upload", retry.GetProperty("type").GetString());
        Assert.Equal(fakePath, retry.GetProperty("payload").GetProperty("localPath").GetString());
    }

    [Fact]
    public async Task Upload_OfAFolder_SaysSoInsteadOfNotFound()
    {
        var dir = Directory.CreateTempSubdirectory("beagle-upload-dir-");
        try
        {
            await Dispatch("transfer:upload", new { localPath = dir.FullName });
            var error = Assert.Single(GetMessages(), m => m.Type == "transfer:error").Payload;
            Assert.Contains("folder", error.GetProperty("error").GetString());
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Download_ValidationFailure_StillCarriesATransferIdAndTheCorrelation()
    {
        await Dispatch("transfer:download", new { path = "../../etc/passwd", correlationId = "corr-8" });
        var error = Assert.Single(GetMessages(), m => m.Type == "transfer:error").Payload;
        Assert.False(string.IsNullOrEmpty(error.GetProperty("transferId").GetString()));
        Assert.Equal("corr-8", error.GetProperty("correlationId").GetString());
        Assert.Equal("download", error.GetProperty("direction").GetString());
    }

    [Fact]
    public async Task Upload_LocalToLocal_Success()
    {
        var sourceDir = Path.Combine(Path.GetTempPath(), $"beagle-upload-src-{Guid.NewGuid():N}");
        var destDir = Path.Combine(Path.GetTempPath(), $"beagle-upload-dst-{Guid.NewGuid():N}");
        Directory.CreateDirectory(sourceDir);

        var sourceFile = Path.Combine(sourceDir, "upload.txt");
        File.WriteAllText(sourceFile, "upload content");
        var destFile = Path.Combine(destDir, "upload.txt");

        try
        {
            await Dispatch("transfer:upload", new { localPath = sourceFile, remotePath = destFile });
            var msgs = GetMessages();

            var complete = msgs.FirstOrDefault(m => m.Type == "transfer:complete");
            Assert.Equal("transfer:complete", complete.Type);
            Assert.True(File.Exists(destFile));
            Assert.Equal("upload content", File.ReadAllText(destFile));
        }
        finally
        {
            if (Directory.Exists(sourceDir)) Directory.Delete(sourceDir, recursive: true);
            if (Directory.Exists(destDir)) Directory.Delete(destDir, recursive: true);
        }
    }

    /// <summary>
    /// A listing downloads from the session that produced it. The handler read <c>sessionId</c>
    /// alone, so a request naming its session manager fell through to the local default.
    /// </summary>
    [Theory]
    [InlineData("transfer:download")]
    [InlineData("transfer:upload")]
    public async Task SingleFileTransfer_ResolvesTheSessionManagerTheRequestNames(string type)
    {
        var asked = new List<string?>();
        var context = new LocalFileContext();
        new TransferMessageHandler(_sender, id => { asked.Add(id); return context; })
            .Register((t, handler) => _routes[t] = handler);
        var root = Directory.CreateTempSubdirectory("beagle-named-session-").FullName;
        try
        {
            var source = Path.Combine(root, "n.bin");
            await File.WriteAllBytesAsync(source, new byte[4]);
            await Dispatch(type, type == "transfer:download"
                ? new { path = source, localPath = Path.Combine(root, "dest"), sessionManagerId = "sm-ssh" }
                : (object)new { localPath = source, remotePath = Path.Combine(root, "up.bin"), sessionManagerId = "sm-ssh" });

            Assert.Equal(["sm-ssh"], asked);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Upload_UnsuccessfulByteWrite_DoesNotReportCompletion()
    {
        var context = new LocalFileContext { RejectWrites = true };
        new TransferMessageHandler(_sender, _ => context).Register((type, handler) => _routes[type] = handler);
        var root = Directory.CreateTempSubdirectory("beagle-rejected-upload-").FullName;
        try
        {
            var source = Path.Combine(root, "source.bin");
            var target = Path.Combine(root, "target.bin");
            await File.WriteAllBytesAsync(source, new byte[] { 0, 255 });
            await Dispatch("transfer:upload", new { localPath = source, remotePath = target });
            Assert.Single(GetMessages(), m => m.Type == "transfer:error");
            Assert.DoesNotContain(GetMessages(), m => m.Type == "transfer:complete");
            Assert.False(File.Exists(target));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upload_OverCapOrGrowth_RejectsBeforeBridgeWrite(bool growAfterSizeCheck)
    {
        var context = new LocalFileContext();
        new TransferMessageHandler(_sender, _ => context).Register((type, handler) => _routes[type] = handler);
        var root = Directory.CreateTempSubdirectory("beagle-upload-cap-").FullName;
        try
        {
            var source = Path.Combine(root, "source.bin");
            using var writer = new FileStream(source, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            writer.SetLength(TransferMessageHandler.MaxUploadBytes + (growAfterSizeCheck ? 0 : 1));
            _transport.OnSend = raw =>
            {
                using var message = JsonDocument.Parse(raw);
                if (growAfterSizeCheck && message.RootElement.GetProperty("type").GetString() == "transfer:started")
                    writer.SetLength(TransferMessageHandler.MaxUploadBytes + 1L);
            };

            await Dispatch("transfer:upload", new { localPath = source, remotePath = Path.Combine(root, "target.bin") });

            var error = Assert.Single(GetMessages(), m => m.Type == "transfer:error");
            Assert.Contains("50 MiB", error.Payload.GetProperty("error").GetString());
            Assert.Equal(0, context.ByteWriteCalls);
            Assert.DoesNotContain(GetMessages(), m => m.Type == "transfer:complete");
            if (!growAfterSizeCheck)
                Assert.DoesNotContain(GetMessages(), m => m.Type == "transfer:started");
        }
        finally { _transport.OnSend = null; Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Upload_ExactlyFiftyMiB_ReachesBridgeIntact()
    {
        var context = new LocalFileContext();
        new TransferMessageHandler(_sender, _ => context).Register((type, handler) => _routes[type] = handler);
        var root = Directory.CreateTempSubdirectory("beagle-upload-boundary-").FullName;
        try
        {
            var source = Path.Combine(root, "source.bin");
            var target = Path.Combine(root, "target.bin");
            using (var writer = File.Create(source))
            {
                writer.SetLength(TransferMessageHandler.MaxUploadBytes);
                writer.Position = TransferMessageHandler.MaxUploadBytes - 1;
                writer.WriteByte(255);
            }

            await Dispatch("transfer:upload", new { localPath = source, remotePath = target });

            Assert.DoesNotContain(GetMessages(), m => m.Type == "transfer:error");
            Assert.Single(GetMessages(), m => m.Type == "transfer:complete");
            Assert.Equal(1, context.ByteWriteCalls);
            using var reader = File.OpenRead(target);
            Assert.Equal(TransferMessageHandler.MaxUploadBytes, reader.Length);
            reader.Position = reader.Length - 1;
            Assert.Equal(255, reader.ReadByte());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task UploadTree_CopiesFoldersAndFilesIntoTheTarget_AndReportsTheMethod()
    {
        var root = Path.Combine(TestTemp.Root, $"beagle-tree-{Guid.NewGuid():N}");
        var src = Path.Combine(root, "proj");
        var dst = Path.Combine(root, "dest");
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        File.WriteAllText(Path.Combine(src, "a.txt"), "A");
        File.WriteAllText(Path.Combine(src, "sub", "b.txt"), "BB");
        var lone = Path.Combine(root, "lone.txt");
        File.WriteAllText(lone, "L");

        try
        {
            await Dispatch("transfer:uploadTree", new
            {
                localPaths = new[] { src, lone }, targetDir = dst, correlationId = "drop-1"
            });
            var msgs = GetMessages();
            var error = msgs.FirstOrDefault(m => m.Type == "transfer:error");
            Assert.True(error.Type is null, $"unexpected transfer:error: {error.Payload}");

            var started = msgs.First(m => m.Type == "transfer:started");
            Assert.Equal("upload", started.Payload.GetProperty("direction").GetString());
            Assert.Equal("drop-1", started.Payload.GetProperty("correlationId").GetString());
            // Announced before the walk, so the total is not known yet; it follows as progress.
            Assert.Equal(JsonValueKind.Null, started.Payload.GetProperty("totalBytes").ValueKind);
            var measured = msgs.First(m => m.Type == "transfer:progress");
            Assert.Equal(3, measured.Payload.GetProperty("files").GetInt32());
            Assert.Equal(4, measured.Payload.GetProperty("totalBytes").GetInt64());
            Assert.Equal(0, measured.Payload.GetProperty("bytesTransferred").GetInt64());

            var complete = msgs.First(m => m.Type == "transfer:complete");
            Assert.Equal(3, complete.Payload.GetProperty("filesTransferred").GetInt32());
            Assert.Equal("copy", complete.Payload.GetProperty("method").GetString());
            Assert.Equal(dst, complete.Payload.GetProperty("targetDir").GetString());
            Assert.Equal("drop-1", complete.Payload.GetProperty("correlationId").GetString());
            // The copy's ticks are in before the completion, which is the last word: posted to the pool, they landed
            // after it, while this test was already reading the list.
            Assert.Contains(msgs, m => m.Type == "transfer:progress" && m.Payload.GetProperty("bytesTransferred").GetInt64() > 0);
            Assert.Equal("transfer:complete", msgs[^1].Type);

            Assert.Equal("A", File.ReadAllText(Path.Combine(dst, "proj", "a.txt")));
            Assert.Equal("BB", File.ReadAllText(Path.Combine(dst, "proj", "sub", "b.txt")));
            Assert.Equal("L", File.ReadAllText(Path.Combine(dst, "lone.txt")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The drop is announced before its tree is walked, and the walk honours the transfer's own
    /// token. The walk used to run first — on a large drop the frontend had no transfer id to
    /// cancel with until it was over.
    /// </summary>
    [Fact]
    public async Task UploadTree_IsCancellableFromItsStartedMessage_BeforeTheTreeIsMeasured()
    {
        var root = Path.Combine(TestTemp.Root, $"beagle-tree-cancel-{Guid.NewGuid():N}");
        var src = Path.Combine(root, "proj");
        var dst = Path.Combine(root, "dest");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "A");
        try
        {
            // Cancel the moment the started message carries an id — i.e. before any measuring.
            _transport.OnSend = raw =>
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.GetProperty("type").GetString() != "transfer:started") return;
                var id = doc.RootElement.GetProperty("payload").GetProperty("transferId").GetString();
                _routes["transfer:cancel"](JsonDocument.Parse(
                    JsonSerializer.Serialize(new { transferId = id })).RootElement.Clone());
            };

            await Dispatch("transfer:uploadTree", new { localPaths = new[] { src }, targetDir = dst })
                .WaitAsync(TestTimeouts.Hang);

            var msgs = GetMessages();
            Assert.Equal("transfer:started", msgs[0].Type);
            var error = Assert.Single(msgs, m => m.Type == "transfer:error");
            Assert.Equal("Transfer cancelled", error.Payload.GetProperty("error").GetString());
            Assert.Equal(msgs[0].Payload.GetProperty("transferId").GetString(),
                error.Payload.GetProperty("transferId").GetString());
            // Nothing past the cancel: no measured total, no completion, nothing written.
            Assert.DoesNotContain(msgs, m => m.Type == "transfer:progress");
            Assert.DoesNotContain(msgs, m => m.Type == "transfer:complete");
            Assert.False(Directory.Exists(dst));
        }
        finally
        {
            _transport.OnSend = null;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UploadTree_MissingItem_RefusesTheWholeDrop()
    {
        await Dispatch("transfer:uploadTree", new
        {
            localPaths = new[] { Path.Combine(Path.GetTempPath(), $"nope-{Guid.NewGuid():N}") },
            targetDir = Path.GetTempPath()
        });
        var error = Assert.Single(GetMessages(), m => m.Type == "transfer:error");
        Assert.Contains("not found", error.Payload.GetProperty("error").GetString());
        Assert.DoesNotContain(GetMessages(), m => m.Type == "transfer:started");
    }

    [Fact]
    public async Task UploadTree_TraversalInTarget_IsRefused()
    {
        await Dispatch("transfer:uploadTree", new
        {
            localPaths = new[] { Path.GetTempPath() }, targetDir = "/srv/../etc"
        });
        var error = Assert.Single(GetMessages(), m => m.Type == "transfer:error");
        Assert.Contains("traversal", error.Payload.GetProperty("error").GetString());
    }

    // ---- transfer:downloadTree ----

    private List<string> UseDownloadsDir(string downloads, ISessionContext? context = null)
    {
        var opened = new List<string>();
        var ctx = context ?? new LocalFileContext();
        var handler = new TransferMessageHandler(_sender, _ => ctx, downloads) { OpenFolder = opened.Add };
        handler.Register((type, h) => _routes[type] = h);
        return opened;
    }

    private static string MakeRemoteTree(string root)
    {
        var src = Path.Combine(root, "host", "proj");
        Directory.CreateDirectory(Path.Combine(src, "nested", "deeper"));
        Directory.CreateDirectory(Path.Combine(src, "empty"));
        File.WriteAllText(Path.Combine(src, "a.txt"), "A");
        File.WriteAllText(Path.Combine(src, "nested", "deeper", "b c.txt"), "BB");
        return src;
    }

    [Fact]
    public async Task DownloadTree_LandsInDownloads_UnderItsName_ThenUnderTheNextFreeOne()
    {
        var root = Path.Combine(TestTemp.Root, $"beagle-dltree-{Guid.NewGuid():N}");
        var downloads = Path.Combine(root, "Downloads");
        var src = MakeRemoteTree(root);
        var opened = UseDownloadsDir(downloads);
        try
        {
            await Dispatch("transfer:downloadTree", new { path = src + "/", sessionManagerId = "sm-1", correlationId = "dl-1" });
            var msgs = GetMessages();
            var error = msgs.FirstOrDefault(m => m.Type == "transfer:error");
            Assert.True(error.Type is null, $"unexpected transfer:error: {error.Payload}");

            var started = msgs.First(m => m.Type == "transfer:started");
            Assert.Equal("dl-1", started.Payload.GetProperty("correlationId").GetString());
            foreach (var key in new[] { "direction", "operation" })
                Assert.Equal("download", started.Payload.GetProperty(key).GetString());
            foreach (var key in new[] { "fileName", "filename" })
                Assert.Equal("proj", started.Payload.GetProperty(key).GetString());
            Assert.Equal("transfer:downloadTree", started.Payload.GetProperty("retry").GetProperty("type").GetString());

            var complete = msgs.First(m => m.Type == "transfer:complete");
            var landed = Path.Combine(downloads, "proj");
            Assert.Equal(landed, complete.Payload.GetProperty("localPath").GetString());
            Assert.Equal(2, complete.Payload.GetProperty("filesTransferred").GetInt32());
            Assert.True(complete.Payload.GetProperty("folder").GetBoolean());
            Assert.Equal("copy", complete.Payload.GetProperty("method").GetString());
            Assert.Equal("A", File.ReadAllText(Path.Combine(landed, "a.txt")));
            Assert.Equal("BB", File.ReadAllText(Path.Combine(landed, "nested", "deeper", "b c.txt")));
            Assert.True(Directory.Exists(Path.Combine(landed, "empty")));

            // Again: never merged into the first, never overwriting it.
            File.WriteAllText(Path.Combine(landed, "a.txt"), "edited");
            await Dispatch("transfer:downloadTree", new { path = src });
            Assert.Equal(Path.Combine(downloads, "proj (2)"),
                GetMessages().Last(m => m.Type == "transfer:complete").Payload.GetProperty("localPath").GetString());
            Assert.Equal("edited", File.ReadAllText(Path.Combine(landed, "a.txt")));
            Assert.Equal(new[] { "proj", "proj (2)" }, Directory.GetDirectories(downloads).Select(p => Path.GetFileName(p)!).Order());

            // Open folder: by transfer id, only for a folder this handler made.
            var id = complete.Payload.GetProperty("transferId").GetString();
            await Dispatch("transfer:openFolder", new { transferId = id, correlationId = "open-1" });
            Assert.Equal(new[] { landed }, opened);
            await Dispatch("transfer:openFolder", new { transferId = "made-up", correlationId = "open-2" });
            Assert.Single(opened);
            Assert.Contains(GetMessages(), m => m.Type.StartsWith("transfer:openFolder") &&
                m.Payload.TryGetProperty("error", out _));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadTree_CancelledFromItsStartedMessage_LeavesNothingBehind()
    {
        var root = Path.Combine(TestTemp.Root, $"beagle-dltree-cancel-{Guid.NewGuid():N}");
        var downloads = Path.Combine(root, "Downloads");
        var src = MakeRemoteTree(root);
        UseDownloadsDir(downloads);
        try
        {
            _transport.OnSend = raw =>
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.GetProperty("type").GetString() != "transfer:started") return;
                var id = doc.RootElement.GetProperty("payload").GetProperty("transferId").GetString();
                _routes["transfer:cancel"](JsonDocument.Parse(
                    JsonSerializer.Serialize(new { transferId = id })).RootElement.Clone());
            };

            await Dispatch("transfer:downloadTree", new { path = src }).WaitAsync(TestTimeouts.Hang);

            var error = Assert.Single(GetMessages(), m => m.Type == "transfer:error");
            Assert.Equal("Transfer cancelled", error.Payload.GetProperty("error").GetString());
            Assert.Equal("download", error.Payload.GetProperty("direction").GetString());
            Assert.DoesNotContain(GetMessages(), m => m.Type == "transfer:complete");
            Assert.Empty(Directory.GetFileSystemEntries(downloads));
        }
        finally
        {
            _transport.OnSend = null;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A transport that fails mid-tree: the half-written staging folder goes, the message is the fixed one.</summary>
    [Fact]
    public async Task DownloadTree_FailureMidTree_RemovesTheStaging_AndSaysWhyWithoutInternals()
    {
        var root = Path.Combine(TestTemp.Root, $"beagle-dltree-fail-{Guid.NewGuid():N}");
        var downloads = Path.Combine(root, "Downloads");
        UseDownloadsDir(downloads, new LocalFileContext
        {
            DownloadOverride = target =>
            {
                Directory.CreateDirectory(Path.Combine(target.StagingDir, "half"));
                File.WriteAllText(Path.Combine(target.StagingDir, "half", "written.txt"), "partial");
                throw new BeagleTerm.Pty.Transport.TreeDownloadException(BeagleTerm.Pty.Transport.TreeDownloadFailure.UnsafeEntry);
            }
        });
        try
        {
            await Dispatch("transfer:downloadTree", new { path = "/srv/secret-host-path/proj" });

            var error = Assert.Single(GetMessages(), m => m.Type == "transfer:error");
            var text = error.Payload.GetProperty("error").GetString()!;
            Assert.Equal(new BeagleTerm.Pty.Transport.TreeDownloadException(
                BeagleTerm.Pty.Transport.TreeDownloadFailure.UnsafeEntry).Message, text);
            Assert.DoesNotContain("secret-host-path", text);
            Assert.Empty(Directory.GetFileSystemEntries(downloads));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("relative/dir", "absolute")]
    [InlineData("/srv/../etc", "traversal")]
    [InlineData("/", "root")]
    public async Task DownloadTree_RefusesBadPathsBeforeStarting(string path, string expected)
    {
        await Dispatch("transfer:downloadTree", new { path });
        var error = Assert.Single(GetMessages(), m => m.Type == "transfer:error");
        Assert.Contains(expected, error.Payload.GetProperty("error").GetString());
        Assert.DoesNotContain(GetMessages(), m => m.Type == "transfer:started");
    }

    [Theory]
    [InlineData("/srv/proj/", "/srv/proj")]
    [InlineData("/", "/")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"C:\Users\me\", @"C:\Users\me")]
    public void TrimRemoteSeparators_KeepsABareRoot(string path, string expected)
        => Assert.Equal(expected, TransferMessageHandler.TrimRemoteSeparators(path));

    [Fact]
    public async Task Cancel_UnknownTransferId_DoesNotThrow()
    {
        await Dispatch("transfer:cancel", new { transferId = "nonexistent" });
        // No error sent -- cancel is best-effort
        Assert.Empty(GetMessages());
    }

    /// <summary>
    /// ISessionContext stub for transfer tests, backed by the local filesystem.
    /// </summary>
    private sealed class LocalFileContext : ISessionContext, ISessionFiles
    {
        public string Id => "test-local";
        public string? Host => null;
        public bool RejectWrites { get; init; }
        public int ByteWriteCalls { get; private set; }

        public async Task<(byte[]? Content, string? MimeType, string? Error)> ServeFileAsync(
            string path, CancellationToken ct = default)
            => File.Exists(path) ? (await File.ReadAllBytesAsync(path, ct), "application/octet-stream", null)
                : (null, null, "File not found");

        public int RangeCalls { get; private set; }
        public bool RangesSupported { get; init; } = true;

        public async Task<(byte[]? Content, string? MimeType, long TotalSize, string? Error)> ServeRangeAsync(
            string path, long offset, long length, CancellationToken ct = default)
        {
            if (!RangesSupported) return (null, null, 0, "Range requests are not supported");
            if (!File.Exists(path)) return (null, null, 0, "File not found");
            RangeCalls++;
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var total = fs.Length;
            var n = (int)Math.Max(0, Math.Min(length, total - offset));
            var buf = new byte[n];
            fs.Seek(offset, SeekOrigin.Begin);
            await fs.ReadExactlyAsync(buf, ct);
            return (buf, "application/octet-stream", total, null);
        }

        public async Task<(bool Success, string? Path, string? Error)> WriteFileBytesAsync(
            string path, string? cwd, byte[] content, CancellationToken ct = default)
        {
            ByteWriteCalls++;
            if (RejectWrites) return (false, null, null);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, content, ct);
            return (true, path, null);
        }

        public Task<BeagleTerm.Pty.Transport.TreeDownloadResult> DownloadTreeAsync(string remotePath,
            BeagleTerm.Pty.Transport.TreeDownloadTarget target,
            IProgress<BeagleTerm.Pty.Transport.TreeDownloadProgress>? progress, CancellationToken ct = default)
            => DownloadOverride is { } fail
                ? Task.FromResult(fail(target))
                : BeagleTerm.Pty.Transport.LocalTreeDownload.CopyAsync(remotePath, target, progress, ct);

        /// <summary>Replaces the copy (a transport that fails mid-tree, say).</summary>
        public Func<BeagleTerm.Pty.Transport.TreeDownloadTarget, BeagleTerm.Pty.Transport.TreeDownloadResult>? DownloadOverride { get; init; }

        // What a local bridge does: copy. The handler must not care which.
        public Task<BeagleTerm.Pty.Transport.TreeUploadResult> UploadTreeAsync(
            IReadOnlyList<string> localPaths, string remoteDir,
            IProgress<BeagleTerm.Pty.Transport.TreeUploadProgress>? progress, CancellationToken ct = default)
            => BeagleTerm.Pty.Transport.LocalTreeCopy.CopyAsync(localPaths, remoteDir, progress, ct);

        public Task<(bool Exists, long Size, string? Error, string? ResolvedPath, bool IsDirectory)> ProbeFileAsync(
            string path, CancellationToken ct = default)
        {
            if (!File.Exists(path))
                return Task.FromResult((false, 0L, (string?)"File not found", (string?)null, false));
            var info = new FileInfo(path);
            return Task.FromResult((true, info.Length, (string?)null, (string?)info.FullName, false));
        }

        public async Task<(string? Content, bool Truncated, long TotalSize, string? Error)> ReadFileContentAsync(
            string path, long maxSize, CancellationToken ct = default)
        {
            if (!File.Exists(path))
                return (null, false, 0, "File not found");
            var info = new FileInfo(path);
            var content = await File.ReadAllTextAsync(path, ct);
            return (content, info.Length > maxSize, info.Length, null);
        }

        public Task<FileEditRead> ReadFileAsync(
            string path, string? cwd, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<FileEditWrite> WriteFileAsync(
            string path, string? cwd, FileEditWriteRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async Task<(string Stdout, string Stderr, int ExitCode)> RunProcessAsync(
            string command, string arguments, string? workingDirectory = null,
            CancellationToken ct = default)
        {
            return await ProcessRunner.RunAsync(command, arguments, ct,
                workingDirectory: workingDirectory, outputEncoding: Encoding.UTF8);
        }

        // Not used by transfer tests:
        public Task<int> ExecuteAsync(string command, Action<OutputBlock> onOutput,
            Action<ObjectData> onObject, Action<string> onError,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Cancel(string? executionId = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(bool UsePty, string? ResolvedCommand)> ResolvePtyAsync(string command, string? sessionManagerId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<EnvironmentInfo> GetEnvironmentInfoAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public string? TranspileBash(string command) => throw new NotSupportedException();
        public void ClearScreen() => throw new NotSupportedException();
        public ISessionFiles Files => this;
        public ISessionEnvironmentVariables EnvironmentVariables => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
        public Action<string>? OnSend { get; set; }
        public event Action<string>? MessageReceived;

        public void Send(string message)
        {
            Messages.Add(message);
            OnSend?.Invoke(message);
        }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }
}
