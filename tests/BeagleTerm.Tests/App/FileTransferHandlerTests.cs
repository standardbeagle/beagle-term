using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The GUI relay for files to and from a terminal's host (<c>files:*</c>), the one path the desktop window and a phone
/// share: an attached file goes to the daemon's own <c>paste.file*</c> in chunks and comes back with what to type; a
/// download is the daemon's capped, sliced <c>file.serve</c>, with a printed path resolved by the daemon first.
/// </summary>
public sealed class FileTransferHandlerTests : IDisposable
{
    private readonly TestTempDir _tmp = TestTempDir.Create("files-relay");
    private string _root => _tmp.Path;

    public void Dispose() => _tmp.Dispose();

    private sealed class Rig
    {
        public readonly RecordingTransport Transport = new();
        public readonly SessionTransportRegistry Registry = new();
        public readonly DaemonBridge Bridge;
        private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

        public readonly string SaveDir;

        public Rig(string root, BeagleTerm.App.Transfers.FinishedDownload.Steps? saveSteps = null)
        {
            SaveDir = Path.Combine(root, "Downloads");
            Bridge = new DaemonBridge(new PasteRpcHandler(Path.Combine(root, "pasted-images")));
            var sender = new MessageSender(Transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var registry = Registry;
            registry.Register("sm-1", new LocalTransportConfig());
            new FileTransferHandler(sender, new SessionManagerBridgeResolver(new StubManager(Bridge), null, registry), () => null,
                () => SaveDir) { SaveSteps = saveSteps }
                .Register((t, h) => _routes[t] = h);
        }

        public async Task<(string Type, JsonElement Payload)> SendAsync(string type, object payload)
        {
            var before = Transport.Snapshot().Length;
            await _routes[type](JsonSerializer.SerializeToElement(payload)).WaitAsync(TestTimeouts.Hang);
            var all = Transport.Snapshot();
            Assert.Equal(before + 1, all.Length);
            using var doc = JsonDocument.Parse(all[^1]);
            return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
        }
    }

    [Fact]
    public async Task AnUploadForASessionThatIsNotKnownNow_WaitsForIt_AndNeverGoesToThisComputer()
    {
        var rig = new Rig(_root);
        rig.Registry.Register("sm-gone", new LocalTransportConfig());
        rig.Registry.RetireWithDaemon("sm-gone");
        foreach (var sessionManagerId in new[] { "sm-gone", "sm-never" })
        {
            foreach (var (type, payload) in new (string, object)[]
            {
                ("files:uploadBegin", new { correlationId = "c", sessionManagerId, name = "a.png", size = 1 }),
                ("files:uploadChunk", new { correlationId = "c", sessionManagerId, uploadId = "u", offset = 0, data = "AA==" }),
                ("files:uploadStatus", new { correlationId = "c", sessionManagerId, uploadId = "u" }),
                ("files:uploadEnd", new { correlationId = "c", sessionManagerId, uploadId = "u" }),
                ("files:uploadAbort", new { correlationId = "c", sessionManagerId, uploadId = "u" }),
                ("files:placeTree", new { correlationId = "c", sessionManagerId, targetDir = "/w", size = 1 }),
                ("files:placeTree", new { correlationId = "c", sessionManagerId, targetDir = "/w", uploadId = "u" }),
            })
            {
                var (answered, error) = await rig.SendAsync(type, payload);
                Assert.Equal(type + ":error", answered);
                Assert.Equal("unreachable", error.GetProperty("code").GetString());
            }
        }
        Assert.False(Directory.Exists(Path.Combine(_root, "pasted-files")));
    }

    [Fact]
    public async Task AnAttachedFile_GoesToTheHostInChunks_AndTheReplySaysWhereAndWhatToType()
    {
        var rig = new Rig(_root);
        var bytes = Enumerable.Range(0, 250_000).Select(i => (byte)i).ToArray();
        var (type, begun) = await rig.SendAsync("files:uploadBegin", new { correlationId = "c1", sessionManagerId = "sm-1", name = "shot.png", size = bytes.Length });
        Assert.Equal("files:uploadBegin:result", type);
        Assert.Equal("c1", begun.GetProperty("correlationId").GetString());
        var id = begun.GetProperty("uploadId").GetString()!;
        Assert.False(begun.GetProperty("forAnswer").GetBoolean());
        var (_, attached) = await rig.SendAsync("files:uploadBegin", new { correlationId = "c0", sessionManagerId = "sm-1", name = "a.png", size = 1, @for = "post:n1", type = "image/png" });
        Assert.True(attached.GetProperty("forAnswer").GetBoolean());

        for (var offset = 0; offset < bytes.Length; offset += 160 * 1024)
        {
            var chunk = bytes.Skip(offset).Take(160 * 1024).ToArray();
            var (t, _) = await rig.SendAsync("files:uploadChunk", new { correlationId = $"k{offset}", uploadId = id, offset, data = Convert.ToBase64String(chunk) });
            Assert.Equal("files:uploadChunk:result", t);
        }
        var (statusType, status) = await rig.SendAsync("files:uploadStatus", new { correlationId = "c8", uploadId = id });
        Assert.Equal("files:uploadStatus:result", statusType);
        Assert.Equal(bytes.Length, status.GetProperty("received").GetInt64());
        var (endType, ended) = await rig.SendAsync("files:uploadEnd", new { correlationId = "c9", uploadId = id });
        Assert.Equal("files:uploadEnd:result", endType);
        var path = ended.GetProperty("path").GetString()!;
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(PasteRpcHandler.InsertText(path), ended.GetProperty("insert").GetString());
        Assert.Equal("shot.png", ended.GetProperty("name").GetString());
    }

    [Fact]
    public async Task WhatWasDropped_IsUnpackedByTheHost_InTheFolderOfThatSession()
    {
        var rig = new Rig(_root);
        rig.Bridge.On("file.placeTree", """{"path":"/w/proj","files":2,"bytes":7}""");
        var (type, asked) = await rig.SendAsync("files:placeTree", new { correlationId = "c1", sessionManagerId = "sm-1", targetDir = "proj", size = 10 });
        Assert.Equal("files:placeTree:result", type);
        Assert.Equal("/w/proj", asked.GetProperty("path").GetString());
        var (_, placed) = await rig.SendAsync("files:placeTree", new { correlationId = "c2", sessionManagerId = "sm-1", targetDir = "/w/proj", uploadId = "u" });
        Assert.Equal(2, placed.GetProperty("files").GetInt32());
        Assert.Equal(7, placed.GetProperty("bytes").GetInt64());
        var (refused, error) = await rig.SendAsync("files:placeTree", new { correlationId = "c3", sessionManagerId = "sm-1", targetDir = "/w/proj" });
        Assert.Equal("files:placeTree:error", refused);
        Assert.Equal("bad-request", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheHostsRefusal_ReachesTheClient_WithItsCode()
    {
        var rig = new Rig(_root);
        var (type, payload) = await rig.SendAsync("files:uploadBegin", new { correlationId = "c1", name = "huge.iso", size = long.MaxValue });
        Assert.Equal("files:uploadBegin:error", type);
        Assert.Equal("disk-full", payload.GetProperty("code").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task ADownloadOfAPrintedPath_IsResolvedByTheHost_ThenServedCappedInSlices()
    {
        var rig = new Rig(_root);
        rig.Bridge.On("process.resolvePath", """{"path":"/w/proj/out/report.pdf","exists":true}""");
        rig.Bridge.On("file.serve", """{"content":"AQID","mimeType":"application/pdf","size":3,"offset":0,"totalSize":3}""");

        var (type, payload) = await rig.SendAsync("files:download", new { correlationId = "c1", path = "out/report.pdf", processId = "p1" });

        Assert.Equal("files:download:result", type);
        Assert.Equal("/w/proj/out/report.pdf", payload.GetProperty("path").GetString());
        Assert.Equal("report.pdf", payload.GetProperty("name").GetString());
        Assert.Equal("AQID", payload.GetProperty("data").GetString());
        Assert.Equal(3, payload.GetProperty("totalSize").GetInt64());
        var resolve = Assert.Single(rig.Bridge.Requests, r => r.Method == "process.resolvePath").Params;
        Assert.Contains("\"processId\":\"p1\"", resolve);
        var serve = Assert.Single(rig.Bridge.Requests, r => r.Method == "file.serve").Params;
        Assert.Contains("\"path\":\"/w/proj/out/report.pdf\"", serve);
        Assert.DoesNotContain("capped", serve);
        Assert.Contains($"\"length\":{FileTransferHandler.DownloadSliceBytes}", serve);
    }

    [Fact]
    public async Task APrintedPathThatNamesNothing_IsNotFound_AndNothingIsServed()
    {
        var rig = new Rig(_root);
        rig.Bridge.On("process.resolvePath", """{"path":"/w/proj/nope.txt","exists":false}""");
        var (type, payload) = await rig.SendAsync("files:download", new { correlationId = "c1", path = "nope.txt", processId = "p1" });
        Assert.Equal("files:download:error", type);
        Assert.Equal("not-found", payload.GetProperty("code").GetString());
        Assert.DoesNotContain(rig.Bridge.Requests, r => r.Method == "file.serve");
    }

    [Fact]
    public async Task AnOlderHost_IsSaidToBeTooOld()
    {
        var rig = new Rig(_root);
        var (type, payload) = await rig.SendAsync("files:download", new { correlationId = "c1", path = "/etc/hosts" });
        Assert.Equal("files:download:error", type);
        Assert.Equal("too-old", payload.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("files:uploadBegin", """{"correlationId":"c1","name":"a"}""")]
    [InlineData("files:uploadChunk", """{"correlationId":"c1","uploadId":"u","offset":0}""")]
    [InlineData("files:uploadEnd", """{"correlationId":"c1"}""")]
    [InlineData("files:download", """{"correlationId":"c1"}""")]
    public async Task AMalformedRequest_IsRefusedWithoutAskingTheDaemon(string type, string json)
    {
        var rig = new Rig(_root);
        var (reply, payload) = await rig.SendAsync(type, JsonDocument.Parse(json).RootElement);
        Assert.Equal(type + ":error", reply);
        Assert.Equal("bad-request", payload.GetProperty("code").GetString());
        Assert.Empty(rig.Bridge.Requests);
    }

    /// <summary>A phone that named a file relative to a terminal is not told where on the host that is, also when it is refused.</summary>
    [Fact]
    public async Task ARefusedDownload_DoesNotSayWhereTheHostHasTheFile()
    {
        var rig = new Rig(_root) { Bridge = { ServesFiles = true } };
        var gone = Path.Combine(_root, "private-folder", "gone.txt");
        rig.Bridge.On("process.resolvePath", JsonSerializer.Serialize(new { exists = true, path = gone }));
        var source = new BeagleTerm.App.Transfers.HostFileSource(
            new SessionManagerBridgeResolver(new StubManager(rig.Bridge), null, new SessionTransportRegistry()));

        var ex = await Assert.ThrowsAsync<BeagleTerm.App.Transfers.FileDownloadException>(
            () => source.OpenAsync(new("gone.txt", "p1", null), CancellationToken.None));

        Assert.Contains("gone.txt", ex.Message);
        Assert.DoesNotContain("private-folder", ex.Message);
    }

    /// <summary>The link that dropped is never used again, and the terminal the path was meant for may have moved on.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("host:a")]
    public async Task ADownload_GoesOnOverANewConnection_ToTheSamePath(string? host)
    {
        var there = Path.Combine(_root, "there.txt");
        await File.WriteAllTextAsync(there, "0123456789");
        var (before, after) = (new Rig(_root) { Bridge = { ServesFiles = true } }, new Rig(_root) { Bridge = { ServesFiles = true } });
        before.Bridge.On("process.resolvePath", JsonSerializer.Serialize(new { exists = true, path = there }));
        after.Bridge.On("process.resolvePath", JsonSerializer.Serialize(new { exists = true, path = Path.Combine(_root, "elsewhere.txt") }));
        var manager = new StubManager(before.Bridge);
        var registry = new SessionTransportRegistry();
        if (host is not null) registry.SetHostLink(new HostLink(host, new LocalTransportConfig(), before.Bridge, 1));
        var source = new BeagleTerm.App.Transfers.HostFileSource(new SessionManagerBridgeResolver(manager, null, registry));
        var file = await source.OpenAsync(new("there.txt", "p1", host), CancellationToken.None);
        var asked = before.Bridge.Requests.Count;

        manager.Bridge = after.Bridge;
        if (host is not null) registry.SetHostLink(new HostLink(host, new LocalTransportConfig(), after.Bridge, 2));
        var rest = await file.Content.ResumeAsync(4, 10, CancellationToken.None);
        Assert.Equal("456789", System.Text.Encoding.UTF8.GetString((await rest.NextAsync(CancellationToken.None))!));
        var again = await file.Reopen(CancellationToken.None);
        Assert.Equal("there.txt", again.Name);
        Assert.Equal("0123456789", System.Text.Encoding.UTF8.GetString((await again.Content.NextAsync(CancellationToken.None))!));

        Assert.Equal(asked, before.Bridge.Requests.Count);
        Assert.DoesNotContain(after.Bridge.Requests, r => r.Method == "process.resolvePath");
    }

    // -- files:saveLocal ---------------------------------------------------------

    [Fact]
    public async Task SaveLocal_OfABuffer_WritesTheTextGiven_AndTheNameIsOnlyAName()
    {
        var rig = new Rig(_root);
        var (type, payload) = await rig.SendAsync("files:saveLocal", new { correlationId = "c1", text = "edited ✓\n", name = "../../etc/notes.md" });
        Assert.Equal("files:saveLocal:result", type);
        var saved = payload.GetProperty("savedTo").GetString()!;
        Assert.Equal(Path.Combine(rig.SaveDir, "notes.md"), saved);
        Assert.Equal("edited ✓\n", await File.ReadAllTextAsync(saved));
        Assert.Empty(rig.Bridge.Requests);

        (_, payload) = await rig.SendAsync("files:saveLocal", new { correlationId = "c2", text = "again", name = "notes.md" });
        Assert.Equal(Path.Combine(rig.SaveDir, "notes (1).md"), payload.GetProperty("savedTo").GetString());
        Assert.Equal("edited ✓\n", await File.ReadAllTextAsync(saved));
        Assert.Empty(Directory.GetFiles(rig.SaveDir, "*.part"));
    }

    /// <summary>The edited text exists nowhere else once the editor closes: a refused rename must not delete it.</summary>
    [Fact]
    public async Task SaveLocal_OfABuffer_ThatCannotBeRenamed_KeepsTheText_AndSaysWhere()
    {
        var rig = new Rig(_root, new((_, _) => throw new UnauthorizedAccessException("denied"), (_, _) => Task.CompletedTask));
        var (type, payload) = await rig.SendAsync("files:saveLocal", new { correlationId = "c1", text = "edited", name = "notes.md" });

        Assert.Equal("files:saveLocal:error", type);
        Assert.Equal("kept", payload.GetProperty("code").GetString());
        var kept = Assert.Single(Directory.GetFiles(rig.SaveDir));
        Assert.Equal("edited", await File.ReadAllTextAsync(kept));
        Assert.EndsWith(kept, payload.GetProperty("error").GetString());
        File.SetAttributes(kept, FileAttributes.Normal);
    }

    [Fact]
    public async Task SaveLocal_WithNothingToSave_IsABadRequest()
    {
        var rig = new Rig(_root);
        // A host's file is a transfer (transfer:download), never this message's.
        var (type, payload) = await rig.SendAsync("files:saveLocal", new { correlationId = "c1", path = "/etc/hosts" });
        Assert.Equal("files:saveLocal:error", type);
        Assert.Equal("bad-request", payload.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("a/b/c.txt", "c.txt")]
    [InlineData("C:\\x\\y.log", "y.log")]
    [InlineData("bad:name?.txt", "bad_name_.txt")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("..", "download")]
    [InlineData("", "download")]
    public void ASavedName_IsOnlyAFileName(string raw, string expected) =>
        Assert.Equal(expected, FileTransferHandler.SafeFileName(raw));

    // -- The phone's browser, viewer and editor ---------------------------------

    [Fact]
    public async Task Locate_IsWhereTheTerminalStands_ElseItsUsersHome()
    {
        var rig = new Rig(_root);
        rig.Bridge.On("process.resolvePath", """{"path":"/w/proj","exists":true}""");
        var (type, payload) = await rig.SendAsync("files:locate", new { correlationId = "c1", sessionManagerId = "sm-1", processId = "p1" });
        Assert.Equal("files:locate:result", type);
        Assert.Equal("/w/proj", payload.GetProperty("path").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        var asked = Assert.Single(rig.Bridge.Requests).Params;
        Assert.Contains("\"path\":\".\"", asked);
        Assert.Contains("\"processId\":\"p1\"", asked);

        // A terminal the host cannot place (no /proc, or gone) opens at home rather than nowhere.
        var lost = new Rig(_root);
        lost.Bridge.On("process.resolvePath", """{"path":".","exists":false}""");
        var (_, fallback) = await lost.SendAsync("files:locate", new { correlationId = "c2", processId = "p1" });
        Assert.Equal(2, lost.Bridge.Requests.Count);
        Assert.Contains("\"path\":\"~\"", lost.Bridge.Requests[1].Params);
        Assert.Equal(".", fallback.GetProperty("path").GetString());
    }

    [Fact]
    public async Task List_IsTheHostsFileTree_OneLevel()
    {
        var rig = new Rig(_root);
        rig.Bridge.On("filetree.list", """{"entries":[{"name":"a.txt","path":"/w/a.txt","kind":"file","size":3,"mtime":"2026-01-01T00:00:00Z"}],"truncated":false}""");
        var (type, payload) = await rig.SendAsync("files:list", new { correlationId = "c1", path = "/w" });
        Assert.Equal("files:list:result", type);
        Assert.Equal("a.txt", payload.GetProperty("entries")[0].GetProperty("name").GetString());
        Assert.Contains("\"depth\":1", Assert.Single(rig.Bridge.Requests).Params);
    }

    [Fact]
    public async Task Complete_IsTheHostsAnswer_ForTheAgentsFolder()
    {
        var rig = new Rig(_root);
        rig.Bridge.On("file.complete", """{"files":["src/app.ts"],"truncated":true}""");
        var (type, payload) = await rig.SendAsync("files:complete", new { correlationId = "c1", cwd = "/w", query = "app" });
        Assert.Equal("files:complete:result", type);
        Assert.Equal("src/app.ts", payload.GetProperty("files")[0].GetString());
        Assert.True(payload.GetProperty("truncated").GetBoolean());
        Assert.Contains("\"query\":\"app\"", Assert.Single(rig.Bridge.Requests).Params);
    }

    [Fact]
    public async Task Read_OfALargeFile_IsCutOnTheHost_AndSaysSoWithTheRealSize()
    {
        var rig = new Rig(_root);
        var path = Path.Combine(_root, "big.log");
        await File.WriteAllTextAsync(path, new string('x', 10_000));
        var (type, payload) = await rig.SendAsync("files:read", new { correlationId = "c1", path, maxBytes = 100 });
        Assert.Equal("files:read:result", type);
        Assert.Equal(100, payload.GetProperty("content").GetString()!.Length);
        Assert.True(payload.GetProperty("truncated").GetBoolean());
        Assert.Equal(10_000, payload.GetProperty("size").GetInt64());
        // A prefix is never something to save back.
        Assert.False(payload.GetProperty("editable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("version").ValueKind);
    }

    [Fact]
    public async Task Read_OfAMissingFile_IsNotFound_NotANewEmptyOne()
    {
        var rig = new Rig(_root);
        var (type, payload) = await rig.SendAsync("files:read", new { correlationId = "c1", path = Path.Combine(_root, "nope.txt") });
        Assert.Equal("files:read:error", type);
        Assert.Equal("not-found", payload.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Save_OfTheVersionThatWasRead_Lands()
    {
        var rig = new Rig(_root);
        var path = Path.Combine(_root, "notes.md");
        await File.WriteAllTextAsync(path, "one\n");
        var (_, read) = await rig.SendAsync("files:read", new { correlationId = "r", path });
        var version = read.GetProperty("version").GetString()!;
        Assert.True(read.GetProperty("editable").GetBoolean());

        var (type, saved) = await rig.SendAsync("files:write", new
        {
            correlationId = "w", path, content = "one\ntwo\n", expectedVersion = version,
            textEncoding = read.GetProperty("textEncoding").GetString(), newline = read.GetProperty("newline").GetString(),
        });
        Assert.Equal("files:write:result", type);
        Assert.True(saved.GetProperty("success").GetBoolean());
        Assert.NotEqual(version, saved.GetProperty("version").GetString());
        Assert.Equal("one\ntwo\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Save_OfAFileThatChangedOnDiskSinceItWasRead_IsRefusedAsAConflict_AndWritesNothing()
    {
        var rig = new Rig(_root);
        var path = Path.Combine(_root, "notes.md");
        await File.WriteAllTextAsync(path, "one\n");
        var (_, read) = await rig.SendAsync("files:read", new { correlationId = "r", path });
        var version = read.GetProperty("version").GetString()!;
        await File.WriteAllTextAsync(path, "someone else\n");

        var (type, reply) = await rig.SendAsync("files:write", new { correlationId = "w", path, content = "mine\n", expectedVersion = version });

        Assert.Equal("files:write:result", type);
        Assert.Equal("modified", reply.GetProperty("conflict").GetProperty("reason").GetString());
        Assert.False(reply.TryGetProperty("success", out _));
        Assert.Equal("someone else\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Save_WithoutTheVersionItWasBasedOn_IsRefused_BeforeTheHostIsAsked()
    {
        var rig = new Rig(_root);
        var path = Path.Combine(_root, "notes.md");
        await File.WriteAllTextAsync(path, "one\n");
        var (type, reply) = await rig.SendAsync("files:write", new { correlationId = "w", path, content = "blind\n" });
        Assert.Equal("files:write:error", type);
        Assert.Equal("bad-request", reply.GetProperty("code").GetString());
        Assert.Empty(rig.Bridge.Requests);
        Assert.Equal("one\n", await File.ReadAllTextAsync(path));
    }

    // -- Stubs ----------------------------------------------------------------

    /// <summary>
    /// A bridge whose <c>paste.*</c> is a real <see cref="PasteRpcHandler"/>, whose <c>file.*</c> is a real
    /// <see cref="FileRpcHandler"/> unless scripted, and everything else scripted.
    /// </summary>
    private sealed class DaemonBridge(PasteRpcHandler paste) : ISessionBridge
    {
        private readonly ConcurrentDictionary<string, JsonRpcResponse> _answers = new();
        private readonly ConcurrentQueue<(string, string)> _log = new();
        private readonly FileRpcHandler _file = new();
        public IReadOnlyList<(string Method, string Params)> Requests => _log.ToArray();

        public void On(string method, string resultJson)
            => _answers[method] = new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement.Clone(), null);

        /// <summary>Otherwise file.serve is as on a host that does not know it.</summary>
        public bool ServesFiles { get; set; }

        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            var json = JsonSerializer.Serialize(@params);
            _log.Enqueue((method, json));
            if (_answers.TryGetValue(method, out var scripted)) return scripted;
            // The daemon's real handlers for what the phone's browser reaches; anything else unscripted is an older host.
            RpcHandlerBase? real = method.StartsWith("paste.", StringComparison.Ordinal) ? paste
                : method is "file.read" or "file.write" || (method == "file.serve" && ServesFiles) ? _file : null;
            if (real is not null)
            {
                using var output = new MemoryStream();
                var client = new ServerClient(new StreamReader(new MemoryStream()),
                    new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
                var request = JsonRpcProtocol.TryParseRequest($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{method}\",\"params\":{json}}}")!;
                await real.HandleAsync(method, client, request, ct);
                var reply = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
                if (reply.TryGetProperty("error", out var e))
                    return new JsonRpcResponse(1L, null, new JsonRpcError(e.GetProperty("code").GetInt32(), e.GetProperty("message").GetString()!,
                        e.TryGetProperty("data", out var d) ? (JsonElement?)d.Clone() : null));
                return new JsonRpcResponse(1L, reply.GetProperty("result").Clone(), null);
            }
            return new JsonRpcResponse(1L, null, new JsonRpcError(-32601, "Method not found"));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class StubManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public ISessionBridge Bridge { get; set; } = bridge;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(Bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public string[] Snapshot() => _messages.ToArray();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
