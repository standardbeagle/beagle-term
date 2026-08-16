using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

// Namespace follows this directory's convention (RequiredParamValidationTests, which already
// covers file.write parameter validation, lives here too). Note the directory name is not the
// namespace: nothing under tests/SessionServer/ is in `BeagleTerm.Tests.SessionServer`, so the
// fast gate's `FullyQualifiedName!~.SessionServer.` clause does not exclude these.
namespace BeagleTerm.Tests.RpcValidation;

/// <summary>
/// Covers the two bounds <c>file.*</c> is required to hold — a resolved relative path stays inside
/// the session cwd, and no call materializes an unbounded amount of a host file — plus
/// <c>file.stat</c>, which exists so callers stop inferring existence and size from a full read.
/// </summary>
public sealed class FileRpcHandlerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"beagle-file-rpc-{Guid.NewGuid():N}");

    public FileRpcHandlerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // --- path resolution ----------------------------------------------------

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("a/../../escape.txt")]
    [InlineData(@"a\..\..\escape.txt")]
    public void ResolveRemotePath_RejectsTraversalSegments(string path)
    {
        Assert.Throws<ArgumentException>(() => FileRpcHandler.ResolveRemotePath(path, _root));
    }

    [Fact]
    public void ResolveRemotePath_RelativePath_StaysUnderCwd()
    {
        var resolved = FileRpcHandler.ResolveRemotePath(Path.Combine("nested", "file.txt"), _root);

        Assert.StartsWith(_root + Path.DirectorySeparatorChar, resolved, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveRemotePath_NormalizesRatherThanReturningInputVerbatim()
    {
        // `./a/./b` and `a/b` name the same file; the resolver must answer with the normalized
        // form so downstream containment checks compare like with like.
        var viaDots = FileRpcHandler.ResolveRemotePath("./a/./b.txt", _root);
        var direct = FileRpcHandler.ResolveRemotePath("a/b.txt", _root);

        Assert.Equal(direct, viaDots);
    }

    [Fact]
    public void ResolveRemotePath_AbsolutePath_IsAllowedAndNormalized()
    {
        // file.* is deliberately an arbitrary-filesystem capability: the file tree and viewer
        // browse the whole host. Absolute paths are accepted, but still normalized.
        var target = Path.Combine(_root, "abs.txt");

        Assert.Equal(Path.GetFullPath(target), FileRpcHandler.ResolveRemotePath(target, null));
    }

    // --- file.stat ----------------------------------------------------------

    [Fact]
    public async Task FileStat_MissingFile_ReportsNotExisting()
    {
        var result = await ResultAsync("file.stat",
            new { path = Path.Combine(_root, "nope.txt") });

        Assert.False(result.GetProperty("exists").GetBoolean());
        Assert.Equal(0, result.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task FileStat_ExistingFile_ReportsByteLength()
    {
        // Multi-byte content: size must be bytes on disk, not UTF-16 character count.
        var path = Path.Combine(_root, "utf8.txt");
        await File.WriteAllTextAsync(path, "héllo", new UTF8Encoding(false));
        var expected = new FileInfo(path).Length;

        var result = await ResultAsync("file.stat", new { path });

        Assert.True(result.GetProperty("exists").GetBoolean());
        Assert.Equal(expected, result.GetProperty("size").GetInt64());
        Assert.Equal(6, expected); // 5 chars, 6 bytes — the distinction under test
    }

    [Fact]
    public async Task FileStat_Directory_IsFlagged()
    {
        var result = await ResultAsync("file.stat", new { path = _root });

        Assert.True(result.GetProperty("exists").GetBoolean());
        Assert.True(result.GetProperty("isDirectory").GetBoolean());
    }

    // --- file.read bounds ---------------------------------------------------

    [Fact]
    public async Task FileRead_MissingFile_ReportsIsNew()
    {
        var result = await ResultAsync("file.read",
            new { path = Path.Combine(_root, "brand-new.txt") });

        Assert.True(result.GetProperty("isNew").GetBoolean());
        Assert.Equal("", result.GetProperty("content").GetString());
    }

    [Fact]
    public async Task FileRead_ExistingFile_ReturnsFullContentUntruncated()
    {
        var path = Path.Combine(_root, "small.txt");
        await File.WriteAllTextAsync(path, "hello world");

        var result = await ResultAsync("file.read", new { path });

        Assert.Equal("hello world", result.GetProperty("content").GetString());
        Assert.False(result.GetProperty("isNew").GetBoolean());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(11, result.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task FileRead_MaxBytes_TruncatesOnHostAndReportsRealSize()
    {
        var path = Path.Combine(_root, "long.txt");
        await File.WriteAllTextAsync(path, new string('x', 10_000));

        var result = await ResultAsync("file.read", new { path, maxBytes = 100 });

        Assert.Equal(100, result.GetProperty("content").GetString()!.Length);
        Assert.True(result.GetProperty("truncated").GetBoolean());
        // The caller learns how big the file actually is, not how much it was handed.
        Assert.Equal(10_000, result.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task FileRead_MaxBytes_NeverWidensTheHandlerCap()
    {
        var path = Path.Combine(_root, "small2.txt");
        await File.WriteAllTextAsync(path, "abc");

        // A caller asking for more than the hard cap must not raise the ceiling.
        var result = await ResultAsync("file.read",
            new { path, maxBytes = FileRpcHandler.MaxFileBytes * 100 });

        Assert.Equal("abc", result.GetProperty("content").GetString());
    }

    [Fact]
    public async Task FileWrite_OverCap_IsRejectedBeforeTouchingDisk()
    {
        var path = Path.Combine(_root, "huge.txt");
        var oversized = new string('y', (int)FileRpcHandler.MaxFileBytes + 1);

        var response = await DispatchAsync("file.write", new { path, content = oversized });

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(File.Exists(path));
    }

    // --- helpers ------------------------------------------------------------

    private static async Task<JsonElement> ResultAsync(string method, object parameters)
    {
        var response = await DispatchAsync(method, parameters);
        Assert.False(response.TryGetProperty("error", out _), response.GetRawText());
        return response.GetProperty("result");
    }

    private static async Task<JsonElement> DispatchAsync(string method, object parameters)
    {
        var handler = new FileRpcHandler();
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
