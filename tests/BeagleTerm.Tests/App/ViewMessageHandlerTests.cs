using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for ViewMessageHandler and supporting types (MimeTypes, viewer type classification,
/// path traversal validation, and message handler integration).
/// </summary>
public class ViewMessageHandlerTests
{
    // ---- MimeTypes.GetMimeType ----

    [Theory]
    [InlineData("file.txt", "text/plain")]
    [InlineData("file.md", "text/markdown")]
    [InlineData("file.json", "application/json")]
    [InlineData("file.cs", "text/x-csharp")]
    [InlineData("file.py", "text/x-python")]
    [InlineData("file.png", "image/png")]
    [InlineData("file.jpg", "image/jpeg")]
    [InlineData("file.mp4", "video/mp4")]
    [InlineData("file.mp3", "audio/mpeg")]
    [InlineData("file.pdf", "application/pdf")]
    [InlineData("file.zip", "application/zip")]
    [InlineData("file.exe", "application/octet-stream")]
    [InlineData("file.unknown", "application/octet-stream")]
    [InlineData("file", "application/octet-stream")]
    public void GetMimeType_ReturnsCorrectType(string filename, string expected)
    {
        Assert.Equal(expected, MimeTypes.GetMimeType(filename));
    }

    [Theory]
    [InlineData("file.TXT", "text/plain")]
    [InlineData("file.JSON", "application/json")]
    [InlineData("file.Png", "image/png")]
    public void GetMimeType_CaseInsensitive(string filename, string expected)
    {
        Assert.Equal(expected, MimeTypes.GetMimeType(filename));
    }

    // ---- ViewMessageHandler.GetViewerType ----

    [Theory]
    [InlineData("text/plain", "text")]
    [InlineData("text/markdown", "text")]
    [InlineData("text/x-csharp", "text")]
    [InlineData("image/png", "image")]
    [InlineData("image/jpeg", "image")]
    [InlineData("image/svg+xml", "image")]
    [InlineData("audio/mpeg", "media")]
    [InlineData("audio/wav", "media")]
    [InlineData("video/mp4", "media")]
    [InlineData("video/webm", "media")]
    [InlineData("application/pdf", "pdf")]
    [InlineData("application/json", "text")]
    [InlineData("application/xml", "text")]
    [InlineData("application/javascript", "text")]
    [InlineData("application/typescript", "text")]
    [InlineData("application/x-ndjson", "text")]
    [InlineData("application/ld+json", "text")]
    [InlineData("application/zip", "binary")]
    [InlineData("application/octet-stream", "binary")]
    public void GetViewerType_ClassifiesCorrectly(string mimeType, string expected)
    {
        Assert.Equal(expected, ViewMessageHandler.GetViewerType(mimeType));
    }

    // ---- TextSniffer (files whose extension says nothing) ----

    [Fact]
    public void Sniffer_AsciiAndUtf8_AreText()
    {
        Assert.True(TextSniffer.LooksLikeText(System.Text.Encoding.UTF8.GetBytes("all:\n\tdotnet build\n")));
        Assert.True(TextSniffer.LooksLikeText(System.Text.Encoding.UTF8.GetBytes("├── café 🚀\r\n")));
        Assert.True(TextSniffer.LooksLikeText(Array.Empty<byte>()));
    }

    [Fact]
    public void Sniffer_NulBytesOrInvalidUtf8_AreBinary()
    {
        Assert.False(TextSniffer.LooksLikeText(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 0x02, 0x01, 0x00 }));
        Assert.False(TextSniffer.LooksLikeText(new byte[] { (byte)'a', 0xC3, 0x28, (byte)'b' }));
    }

    [Fact]
    public void Sniffer_Utf16WithBom_IsText()
    {
        var bytes = new byte[] { 0xFF, 0xFE }.Concat(System.Text.Encoding.Unicode.GetBytes("hello")).ToArray();
        Assert.True(TextSniffer.LooksLikeText(bytes));
    }

    [Fact]
    public void Sniffer_ForgivesASequenceCutAtTheEndOfAFullSlice()
    {
        // The slice is the file's head, and may end inside a multi-byte character.
        var text = new string('a', TextSniffer.SniffBytes - 1) + "é"; // é is two bytes
        var head = System.Text.Encoding.UTF8.GetBytes(text)[..TextSniffer.SniffBytes];
        Assert.True(TextSniffer.LooksLikeText(head));
    }

    [Fact]
    public void Sniffer_MostlyControlBytes_IsBinary()
    {
        var bytes = Enumerable.Range(0, 200).Select(i => (byte)(i % 2 == 0 ? 0x01 : 'a')).ToArray();
        Assert.False(TextSniffer.LooksLikeText(bytes));
    }

    [Theory]
    [InlineData("Makefile", false)]
    [InlineData(".gitignore", false)]
    [InlineData("data.jsonl", false)]
    [InlineData("app.exe", true)]
    [InlineData("notes.TXT", true)]
    public void IsKnownExtension_OnlyForTableEntries(string path, bool expected)
    {
        Assert.Equal(expected, MimeTypes.IsKnownExtension(path));
    }

    // ---- ViewMessageHandler.PathContainsTraversal ----

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("/home/../../../etc/passwd")]
    [InlineData("foo/../../bar")]
    [InlineData("..")]
    [InlineData("foo/..")]
    [InlineData("C:\\Users\\..\\..\\Windows\\system32")]
    public void PathContainsTraversal_DetectsTraversal(string path)
    {
        Assert.True(ViewMessageHandler.PathContainsTraversal(path));
    }

    [Fact]
    public void PathContainsTraversal_DetectsNullByte()
    {
        Assert.True(ViewMessageHandler.PathContainsTraversal("file.txt\0.exe"));
    }

    [Theory]
    [InlineData("/home/user/file.txt")]
    [InlineData("C:\\Users\\user\\file.txt")]
    [InlineData("relative/path/file.txt")]
    [InlineData("file.txt")]
    [InlineData("/work/my..file.txt")]
    public void PathContainsTraversal_AllowsValidPaths(string path)
    {
        Assert.False(ViewMessageHandler.PathContainsTraversal(path));
    }

    // ---- Message handler integration (view:open, view:readFile) ----

    private readonly RecordingTransport _transport;
    private readonly MessageSender _sender;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes;

    public ViewMessageHandlerTests()
    {
        _transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        _sender = new MessageSender(_transport, jsonOptions);

        // Use test constructor with a local file-backed context stub.
        var context = new LocalFileSessionContext();
        var handler = new ViewMessageHandler(_sender, _ => context);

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
    public async Task ViewOpen_NonexistentFile_ReturnsNotFound()
    {
        await Dispatch("view:open", new { path = "C:\\nonexistent\\file.txt" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("view:info", msgs[0].Type);
        Assert.False(msgs[0].Payload.GetProperty("exists").GetBoolean());
    }

    [Fact]
    public async Task ViewOpen_EveryKind_CarriesAFileUrl_WithOrWithoutASession()
    {
        using var media = new MediaServer(new ViewFileServer(), null!);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new ViewMessageHandler(_sender, _ => new LocalFileSessionContext(), media)
            .Register((type, h) => routes[type] = h);
        using var tmp = TestTempDir.Create("view");
        string dir = tmp;
        var video = Path.Combine(dir, "clip.mkv");
        var text = Path.Combine(dir, "note.txt");
        File.WriteAllBytes(video, [1]);
        File.WriteAllText(text, "x");
        await routes["view:open"](JsonDocument.Parse(JsonSerializer.Serialize(new { path = video, sessionId = "s1" })).RootElement);
        await routes["view:open"](JsonDocument.Parse(JsonSerializer.Serialize(new { path = text })).RootElement);

        var msgs = GetMessages();
        Assert.Equal("media", msgs[0].Payload.GetProperty("viewerType").GetString());
        var mediaUrl = msgs[0].Payload.GetProperty("fileUrl").GetString();
        Assert.StartsWith("http://127.0.0.1:", mediaUrl);
        Assert.Contains("&session=s1", mediaUrl);
        Assert.Equal("text", msgs[1].Payload.GetProperty("viewerType").GetString());
        // A local file: same server, no session on the URL.
        var textUrl = msgs[1].Payload.GetProperty("fileUrl").GetString();
        Assert.StartsWith("http://127.0.0.1:", textUrl);
        Assert.DoesNotContain("session=", textUrl);
    }

    // A folder is the host's to say: view:info carries isDirectory (and no preview fields), and
    // the page shows the folder's listing. It used to answer as a zero-byte file, "No preview".
    [Fact]
    public async Task ViewOpen_AFolder_IsReportedAsOne()
    {
        using var tmp = TestTempDir.Create("view");
        string dir = tmp;
        Directory.CreateDirectory(Path.Combine(dir, "scripts"));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new ViewMessageHandler(_sender, _ => new LocalFileSessionContext { SessionCwd = dir }, null)
            .Register((type, h) => routes[type] = h);

        await routes["view:open"](JsonDocument.Parse(JsonSerializer.Serialize(
            new { path = "scripts", sessionManagerId = "sm-1", correlationId = "c1" })).RootElement);

        var (type, payload) = Assert.Single(GetMessages());
        Assert.Equal("view:info", type);
        Assert.True(payload.GetProperty("exists").GetBoolean());
        Assert.True(payload.GetProperty("isDirectory").GetBoolean());
        Assert.Equal(Path.Combine(dir, "scripts"), payload.GetProperty("path").GetString());
        Assert.False(payload.TryGetProperty("viewerType", out _));
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    // The host resolves a relative path (against the session's live cwd) and says where it landed;
    // view:info carries THAT path, and the preview URL names it, so the viewer, the persisted
    // attachment and every later request address the file absolutely — a later `cd` moves nothing.
    [Fact]
    public async Task ViewOpen_RelativePath_RepliesWithTheHostResolvedPath()
    {
        using var tmp = TestTempDir.Create("view");
        string dir = tmp;
        Directory.CreateDirectory(Path.Combine(dir, "docs"));
        var readme = Path.Combine(dir, "docs", "README.md");
        File.WriteAllText(readme, "# hi");
        using var media = new MediaServer(new ViewFileServer(), null!);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new ViewMessageHandler(_sender, _ => new LocalFileSessionContext { SessionCwd = dir }, media)
            .Register((type, h) => routes[type] = h);

        await routes["view:open"](JsonDocument.Parse(JsonSerializer.Serialize(
            new { path = Path.Combine("docs", "README.md"), sessionManagerId = "sm-1", correlationId = "c1" })).RootElement);

        var (type, payload) = Assert.Single(GetMessages());
        Assert.Equal("view:info", type);
        Assert.True(payload.GetProperty("exists").GetBoolean());
        Assert.Equal(readme, payload.GetProperty("path").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        var url = payload.GetProperty("fileUrl").GetString()!;
        Assert.Contains("path=" + Uri.EscapeDataString(readme), url);
        Assert.Contains("&session=sm-1", url);
    }

    [Fact]
    public async Task ViewOpen_ExistingFile_ReturnsInfo()
    {
        // Use a file we know exists
        var path = typeof(ViewMessageHandlerTests).Assembly.Location;
        await Dispatch("view:open", new { path });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("view:info", msgs[0].Type);
        Assert.True(msgs[0].Payload.GetProperty("exists").GetBoolean());
        Assert.True(msgs[0].Payload.GetProperty("size").GetInt64() > 0);
    }

    [Fact]
    public async Task ViewReadFile_NonexistentFile_ReturnsError()
    {
        await Dispatch("view:readFile", new { path = "C:\\nonexistent\\file.txt" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("view:fileContent", msgs[0].Type);
        Assert.True(msgs[0].Payload.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task ViewReadFile_ExistingTextFile_ReturnsContent()
    {
        // Create a temp file
        using var dir = TestTempDir.Create("view");
        var tmpFile = dir.File("hello.txt");
        File.WriteAllText(tmpFile, "hello world");
        await Dispatch("view:readFile", new { path = tmpFile });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("view:fileContent", msgs[0].Type);
        Assert.Equal("hello world", msgs[0].Payload.GetProperty("content").GetString());
        Assert.False(msgs[0].Payload.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task ViewOpen_UnknownSession_SaysTheHostIsUnavailable_NotTheRawError()
    {
        // A viewer panel restored after a daemon handover asked with a session id minted before it:
        // the panel showed "Session '<id>' is not registered." as its whole content. The reply now
        // flags the session as unavailable, so the viewer waits for its host instead.
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new ViewMessageHandler(_sender, id => throw new UnknownSessionException(id ?? ""))
            .Register((type, h) => routes[type] = h);
        await routes["view:open"](JsonDocument.Parse(JsonSerializer.Serialize(
            new { path = "/home/u/notes/SKILL.md", sessionId = "sm-before-handover", correlationId = "c1" })).RootElement);

        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("view:info", msgs[0].Type);
        Assert.False(msgs[0].Payload.GetProperty("exists").GetBoolean());
        Assert.True(msgs[0].Payload.GetProperty("sessionUnavailable").GetBoolean());
        Assert.Equal("c1", msgs[0].Payload.GetProperty("correlationId").GetString());
        // No error text at all: the page would read it as a failed request and show it as the content.
        Assert.False(msgs[0].Payload.TryGetProperty("error", out _));
        Assert.DoesNotContain("not registered", msgs[0].Payload.GetRawText());
    }

    [Fact]
    public async Task ViewOpen_TraversalPath_FailsOnViewInfo()
    {
        // ViewerOverlay waits on view:info only; a rejection on any other type leaves it spinning.
        await Dispatch("view:open", new { path = "../../etc/passwd" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("view:info", msgs[0].Type);
        Assert.False(msgs[0].Payload.GetProperty("exists").GetBoolean());
        Assert.Equal("view: path contains invalid traversal sequence", msgs[0].Payload.GetProperty("error").GetString());
    }

    [Fact]
    public void AllViewHandlers_Registered()
    {
        Assert.True(_routes.ContainsKey("view:open"));
        Assert.True(_routes.ContainsKey("view:readFile"));
        Assert.True(_routes.ContainsKey("view:openExternal"));
    }

    // ---- HandleViewOpenExternal ----

    [Fact]
    public async Task ViewOpenExternal_NonexistentFile_ReturnsError()
    {
        await Dispatch("view:openExternal", new { path = "/nonexistent/file.docx" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("view:openExternal:result", msgs[0].Type);
        Assert.False(msgs[0].Payload.GetProperty("success").GetBoolean());
        Assert.Equal("File not found locally. Use /download to transfer remote files first.", msgs[0].Payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// The viewer shows a WSL or SSH file, and this computer has another file at the same path: that one was opened.
    /// The path here is missing on purpose, so a regression opens nothing on the machine that runs the test.
    /// </summary>
    [Theory]
    [InlineData("wsl://Ubuntu", "Ubuntu")]
    [InlineData("workspace://me@devbox:22", "devbox")]
    public async Task ViewOpenExternal_AFileOfAnotherHost_IsNeverLookedForHere(string uri, string host)
    {
        using var contexts = new BeagleTerm.PowerShell.SessionContextManager(new BeagleTerm.Tests.PowerShell.FakeBridgeManager(), new BeagleTerm.Tests.PowerShell.FakeBridgeManager());
        contexts.RegisterBridgeSession("sm-far", BeagleTerm.Pty.Transport.TransportConfig.Parse(uri)!);
        new ViewMessageHandler(_sender, contexts).Register((type, h) => _routes[type] = h);

        await Dispatch("view:openExternal", new { path = "/nonexistent/file.docx", sessionId = "sm-far" });

        var (type, payload) = Assert.Single(GetMessages());
        Assert.Equal("view:openExternal:result", type);
        Assert.False(payload.GetProperty("success").GetBoolean());
        Assert.Equal($"This file is on {host}. Choose Save to computer, then open the copy.", payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ViewOpenExternal_TraversalPath_ReturnsError()
    {
        await Dispatch("view:openExternal", new { path = "../../etc/passwd" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        // One channel per method: a rejection is an outcome like any other, so it goes out where
        // every other openExternal outcome does. A `view:openExternal:error` has no subscriber.
        Assert.Equal("view:openExternal:result", msgs[0].Type);
        Assert.False(msgs[0].Payload.GetProperty("success").GetBoolean());
        Assert.Equal("view: path contains invalid traversal sequence",
            msgs[0].Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ViewOpenExternal_EmptyPath_ReturnsError()
    {
        await Dispatch("view:openExternal", new { path = "" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("view:openExternal:result", msgs[0].Type);
        Assert.False(msgs[0].Payload.GetProperty("success").GetBoolean());
        Assert.Equal("view: path is required", msgs[0].Payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// TreeViewer waits on <c>view:fileContent</c>, keyed by path, and clears its own loading
    /// state only there — a rejection anywhere else leaves the viewer spinning forever.
    /// </summary>
    [Theory]
    [InlineData("../../etc/passwd", "view: path contains invalid traversal sequence")]
    [InlineData("", "view: path is required")]
    public async Task ViewReadFile_RejectedPath_FailsOnViewFileContent(string path, string expected)
    {
        await Dispatch("view:readFile", new { path });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("view:fileContent", msgs[0].Type);
        Assert.Equal(path, msgs[0].Payload.GetProperty("path").GetString());
        Assert.Equal(expected, msgs[0].Payload.GetProperty("error").GetString());
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
        public event Action<string>? MessageReceived;

        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }

    /// <summary>
    /// Minimal ISessionContext stub that delegates file ops to the local filesystem.
    /// Only file-related methods are implemented; others throw since they are not exercised.
    /// </summary>
    private sealed class LocalFileSessionContext : ISessionContext, ISessionFiles
    {
        public string Id => "test";
        public string? Host => null;

        /// <summary>Stands in for the host's session cwd: what a relative path resolves against.</summary>
        public string? SessionCwd { get; init; }

        public Task<(bool Exists, long Size, string? Error, string? ResolvedPath, bool IsDirectory)> ProbeFileAsync(
            string path, CancellationToken ct = default)
        {
            var resolved = SessionCwd is not null && !Path.IsPathRooted(path) ? Path.Combine(SessionCwd, path) : path;
            if (Directory.Exists(resolved))
                return Task.FromResult((true, 0L, (string?)null, (string?)Path.GetFullPath(resolved), true));
            if (!File.Exists(resolved))
                return Task.FromResult((false, 0L, (string?)"File not found", (string?)null, false));
            var info = new FileInfo(resolved);
            return Task.FromResult((true, info.Length, (string?)null, (string?)info.FullName, false));
        }

        public async Task<(string? Content, bool Truncated, long TotalSize, string? Error)> ReadFileContentAsync(
            string path, long maxSize, CancellationToken ct = default)
        {
            if (!File.Exists(path))
                return (null, false, 0, "File not found");
            var info = new FileInfo(path);
            var truncated = info.Length > maxSize;
            string content;
            if (truncated)
            {
                using var reader = new StreamReader(path);
                var buffer = new char[maxSize];
                var read = await reader.ReadAsync(buffer, 0, (int)maxSize);
                content = new string(buffer, 0, read);
            }
            else
            {
                content = await File.ReadAllTextAsync(path, ct);
            }
            return (content, truncated, info.Length, null);
        }

        // Unused in view handler tests — throw to catch accidental calls.
        public Task<int> ExecuteAsync(string command, Action<OutputBlock> onOutput,
            Action<ObjectData> onObject, Action<string> onError,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Cancel(string? executionId = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(bool UsePty, string? ResolvedCommand)> ResolvePtyAsync(string command, string? sessionManagerId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<EnvironmentInfo> GetEnvironmentInfoAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public string? TranspileBash(string command) => throw new NotSupportedException();
        public void ClearScreen() => throw new NotSupportedException();
        public ISessionFiles Files => this;
        public ISessionEnvironmentVariables EnvironmentVariables => throw new NotSupportedException();
        public Task<(byte[]? Content, string? MimeType, string? Error)> ServeFileAsync(
            string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(bool Success, string? Path, string? Error)> WriteFileBytesAsync(
            string path, string? cwd, byte[] content, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(string Stdout, string Stderr, int ExitCode)> RunProcessAsync(
            string command, string arguments, string? workingDirectory = null,
            CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<FileEditRead> ReadFileAsync(
            string path, string? cwd, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<FileEditWrite> WriteFileAsync(
            string path, string? cwd, FileEditWriteRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public void Dispose() { }
    }
}
