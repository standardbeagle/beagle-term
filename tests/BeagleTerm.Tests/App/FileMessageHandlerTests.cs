using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for FileMessageHandler file:read and file:write via session context.
/// The local-only OS handlers (openInExplorer, open, openTerminal) have been removed;
/// since they launch external processes.
/// </summary>
public class FileMessageHandlerTests : IDisposable
{
    private readonly RecordingTransport _transport;
    private readonly MessageSender _sender;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes;
    private readonly StubSessionContext _context;

    public FileMessageHandlerTests()
    {
        _transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        _sender = new MessageSender(_transport, jsonOptions);

        _context = new StubSessionContext();
        var handler = new FileMessageHandler(_sender, null!, _ => _context);

        _routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => _routes[type] = h);
    }

    public void Dispose()
    {
        _context.Dispose();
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

    // ---- Registration ----

    [Fact]
    public void AllFileHandlers_Registered()
    {
        Assert.True(_routes.ContainsKey("file:read"));
        Assert.True(_routes.ContainsKey("file:write"));
    }

    [Fact]
    public void LocalOnlyOsHandlers_AreNotRegistered()
    {
        // file:open / file:openInExplorer / file:openTerminal were registered but never sent, and
        // each took a raw path with no sessionId and acted on the GUI's machine — so the first
        // caller from a remote file tree would have opened explorer.exe on a path that only
        // exists on the session host. Asserting their ABSENCE keeps them from drifting back in
        // without going through the session like every other file operation here.
        Assert.False(_routes.ContainsKey("file:open"));
        Assert.False(_routes.ContainsKey("file:openInExplorer"));
        Assert.False(_routes.ContainsKey("file:openTerminal"));
    }

    // ---- file:read ----

    [Fact]
    public async Task FileRead_ExistingFile_ReturnsContent()
    {
        var tmpFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmpFile, "hello edit");
            await Dispatch("file:read", new { path = tmpFile, requestId = "r1" });
            var msgs = GetMessages();
            Assert.Single(msgs);
            Assert.Equal("file:read:result", msgs[0].Type);
            Assert.Equal("hello edit", msgs[0].Payload.GetProperty("content").GetString());
            Assert.Equal("r1", msgs[0].Payload.GetProperty("requestId").GetString());
            Assert.False(msgs[0].Payload.GetProperty("isNew").GetBoolean());
        }
        finally
        {
            File.Delete(tmpFile);
        }
    }

    [Fact]
    public async Task FileRead_NonexistentFile_ReturnsIsNew()
    {
        await Dispatch("file:read", new { path = "/tmp/nonexistent_file_42.txt", requestId = "r2" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("file:read:result", msgs[0].Type);
        Assert.True(msgs[0].Payload.GetProperty("isNew").GetBoolean());
        Assert.Equal("", msgs[0].Payload.GetProperty("content").GetString());
    }

    [Fact]
    public async Task FileRead_WithSessionId_UsesContextResolver()
    {
        var tmpFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmpFile, "session content");
            await Dispatch("file:read", new { path = tmpFile, requestId = "r3", sessionId = "sess-1" });
            var msgs = GetMessages();
            Assert.Single(msgs);
            Assert.Equal("file:read:result", msgs[0].Type);
            Assert.Equal("session content", msgs[0].Payload.GetProperty("content").GetString());
        }
        finally
        {
            File.Delete(tmpFile);
        }
    }

    [Fact]
    public async Task FileRead_PrefersSessionManagerIdOverSessionId()
    {
        string? seen = null;
        var recordingContext = new StubSessionContext();
        var handler = new FileMessageHandler(_sender, null!, id =>
        {
            seen = id;
            return recordingContext;
        });
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);

        await Dispatch2(routes, "file:read", new
        {
            path = "/some/path",
            requestId = "r-pref",
            sessionManagerId = "sm-1",
            sessionId = "legacy-2"
        });

        Assert.Equal("sm-1", seen);
    }

    private static Task Dispatch2(Dictionary<string, Func<JsonElement, Task>> routes, string type, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var element = JsonDocument.Parse(json).RootElement;
        return routes[type](element);
    }

    [Fact]
    public async Task FileRead_ErrorFromContext_ReturnsError()
    {
        _context.ForceReadError = "disk failure";
        await Dispatch("file:read", new { path = "/some/path", requestId = "r4" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("file:read:result", msgs[0].Type);
        Assert.Equal("disk failure", msgs[0].Payload.GetProperty("error").GetString());
    }

    // ---- file:write ----

    [Fact]
    public async Task FileWrite_CreatesFile()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"fmh_test_{Guid.NewGuid()}.txt");
        try
        {
            await Dispatch("file:write", new { path = tmpFile, content = "written content", requestId = "w1" });
            var msgs = GetMessages();
            Assert.Single(msgs);
            Assert.Equal("file:write:result", msgs[0].Type);
            Assert.True(msgs[0].Payload.GetProperty("success").GetBoolean());
            Assert.Equal(tmpFile, msgs[0].Payload.GetProperty("path").GetString());
            Assert.Equal("written content", File.ReadAllText(tmpFile));
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    [Fact]
    public async Task FileWrite_OverwritesExistingFile()
    {
        var tmpFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmpFile, "old content");
            await Dispatch("file:write", new { path = tmpFile, content = "new content", requestId = "w2" });
            var msgs = GetMessages();
            Assert.Single(msgs);
            Assert.Equal("file:write:result", msgs[0].Type);
            Assert.True(msgs[0].Payload.GetProperty("success").GetBoolean());
            Assert.Equal("new content", File.ReadAllText(tmpFile));
        }
        finally
        {
            File.Delete(tmpFile);
        }
    }

    [Fact]
    public async Task FileWrite_ErrorFromContext_ReturnsError()
    {
        _context.ForceWriteError = "read-only filesystem";
        await Dispatch("file:write", new { path = "/some/path", content = "data", requestId = "w3" });
        var msgs = GetMessages();
        Assert.Single(msgs);
        Assert.Equal("file:write:result", msgs[0].Type);
        Assert.Equal("read-only filesystem", msgs[0].Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task FileRead_NoRequestId_ReplyCarriesNoId()
    {
        // Absent, not "": an empty id matches any other empty id (the correlation-ids rule).
        var tmpFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmpFile, "data");
            await Dispatch("file:read", new { path = tmpFile });
            var msgs = GetMessages();
            Assert.Single(msgs);
            Assert.False(msgs[0].Payload.TryGetProperty("requestId", out _));
            Assert.False(msgs[0].Payload.TryGetProperty("correlationId", out _));
        }
        finally
        {
            File.Delete(tmpFile);
        }
    }

    // ---- Test helpers ----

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
    /// Stub ISessionContext that delegates file read/write to the local filesystem,
    /// with optional forced error injection for testing error paths.
    /// </summary>
    private sealed class StubSessionContext : ISessionContext
    {
        public string? ForceReadError { get; set; }
        public string? ForceWriteError { get; set; }

        public string Id => "test";
        public string? Host => null;

        public Task<(string? Content, bool IsNew, string? Error)> ReadFileAsync(
            string path, string? cwd, CancellationToken ct = default)
        {
            if (ForceReadError != null)
                return Task.FromResult<(string?, bool, string?)>((null, false, ForceReadError));

            var resolved = string.IsNullOrEmpty(cwd) || Path.IsPathRooted(path)
                ? path
                : Path.Combine(cwd, path);

            if (!File.Exists(resolved))
                return Task.FromResult<(string?, bool, string?)>(("", true, null));

            var content = File.ReadAllText(resolved);
            return Task.FromResult<(string?, bool, string?)>((content, false, null));
        }

        public Task<(bool Success, string? Path, string? Error)> WriteFileAsync(
            string path, string? cwd, string content, CancellationToken ct = default)
        {
            if (ForceWriteError != null)
                return Task.FromResult<(bool, string?, string?)>((false, null, ForceWriteError));

            var resolved = string.IsNullOrEmpty(cwd) || System.IO.Path.IsPathRooted(path)
                ? path
                : System.IO.Path.Combine(cwd, path);

            var directory = System.IO.Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(resolved, content);
            return Task.FromResult<(bool, string?, string?)>((true, resolved, null));
        }

        public Task<(bool Exists, long Size, string? Error)> ProbeFileAsync(
            string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<(string? Content, bool Truncated, long TotalSize, string? Error)> ReadFileContentAsync(
            string path, long maxSize, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> ExecuteAsync(string command, Action<OutputBlock> onOutput,
            Action<ObjectData> onObject, Action<string> onError,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Cancel() => throw new NotSupportedException();
        public TabCompletionResult? GetCompletions(string input, int cursorPosition,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(bool UsePty, string? ResolvedCommand)> ResolvePtyAsync(string command, string? sessionManagerId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public (string editor, string[] args) ResolveEditor() => throw new NotSupportedException();
        public Task<EnvironmentInfo> GetEnvironmentInfoAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public List<ObjectData> GetChildren(string directoryPath) => throw new NotSupportedException();
        public Task<Dictionary<string, string>> GetEnvironmentVariablesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> SetEnvironmentVariableAsync(string name, string value, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteEnvironmentVariableAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
        public string? TranspileBash(string command) => throw new NotSupportedException();
        public void ClearScreen() => throw new NotSupportedException();
        public Task<(string Stdout, string Stderr, int ExitCode)> RunProcessAsync(
            string command, string arguments, string? workingDirectory = null,
            CancellationToken ct = default) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
