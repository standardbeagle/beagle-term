using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management.Automation;
using System.Text;
using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// Measurement (reported, never asserted beyond delivery) of the daemon half of the rich-row path: <c>sm.exec</c> of a command
/// that emits N file rows, through <see cref="SmRpcHandler"/> (conversion, redaction, the console transcript with a real
/// <see cref="TranscriptStore"/>, notification serialization) onto a client's wire. Prints one <c>ROWBENCH</c> line per
/// case; asserts only that every row arrived, in order. 
/// <list type="bullet">
/// <item><c>synthetic</c> — N pre-built <c>PsBash.LsEntry</c>-shaped objects already in a variable: the daemon's own
/// per-row cost with no producer cost.</item>
/// <item><c>ls</c> — <c>ls &lt;dir&gt;</c> in bash mode, as the user types it: the transpiler, ps-bash's
/// <c>Invoke-BashLs</c> and everything after it.</item>
/// <item><c>ls-only</c> — <c>Invoke-BashLs</c> with its objects discarded, timed inside the runspace: the producer
/// alone.</item>
/// <item><c>gci</c> — <c>Get-ChildItem &lt;dir&gt;</c> of empty files: real <c>FileInfo</c> rows, whose members the daemon
/// reads. <see cref="MemberCosts"/> says what each member costs (<c>ROWMEMBER</c> lines).</item>
/// </list>
/// <code>
/// dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~RowPathProbe" -l "console;verbosity=detailed"
/// </code>
/// </summary>
[Trait("Category", "Perf")]
[Collection("IntegrationServer")]
public sealed class RowPathProbe : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(5);
    private static bool s_warmed;

    private readonly ITestOutputHelper _out;
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly TestTempDir _rootTemp = TestTempDir.Create("rowbench");
    private string _root => _rootTemp.Path;
    private TranscriptStore _store = null!;
    private SmRpcHandler _handler = null!;
    private long _nextId;

    public RowPathProbe(ITestOutputHelper output) => _out = output;

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(Path.Combine(_root, "transcripts"));
        _handler = new SmRpcHandler(new SessionManagerRegistry(_managers, new(), new()), _store);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var m in _managers.Values)
        {
            try { m.Dispose(); } catch { /* best effort */ }
        }
        await _store.DisposeAsync();
        _rootTemp.Dispose();
    }

    [Theory]
    [InlineData("synthetic", 2000, false)]
    [InlineData("synthetic", 2000, true)]
    [InlineData("synthetic", 10000, false)]
    [InlineData("synthetic", 10000, true)]
    [InlineData("ls", 2000, false)]
    [InlineData("ls", 2000, true)]
    [InlineData("ls", 10000, false)]
    [InlineData("ls", 10000, true)]
    [InlineData("gci", 3000, true)]
    public async Task Measure(string workload, int rows, bool batches)
    {
        var wire = new RowWire();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(wire, new UTF8Encoding(false)) { AutoFlush = true });
        var connect = await Call(client, wire, "sm.connect",
            new { connectionKind = "local", sessionKey = $"rowbench-{workload}-{rows}-{batches}" });
        var sessionId = connect.GetProperty("result").GetProperty("sessionManagerId").GetString()!;

        var dir = Path.Combine(_root, $"dir-{workload}-{rows}-{batches}");
        Directory.CreateDirectory(dir);
        string command;
        bool bashMode;
        if (workload == "synthetic")
        {
            await RunToCompletion(client, wire, sessionId,
                $"$global:__rows = foreach ($i in 1..{rows}) {{ $o = [pscustomobject]@{{ Name = \"file-$i.txt\"; " +
                "FullPath = \"/work/bench/file-$i.txt\"; IsDirectory = $false; IsSymlink = $false; SizeBytes = [long]$i; " +
                "Permissions = '-rw-r--r--'; LinkCount = 1; Owner = 'beagle'; Group = 'beagle'; " +
                "LastModified = [datetime]'2026-11-30T10:00:00'; AccessTime = [datetime]'2026-11-30T10:00:00'; " +
                "BirthTime = [datetime]'2026-11-30T10:00:00'; BashText = '' }; " +
                "$o.PSObject.TypeNames.Insert(0, 'PsBash.LsEntry'); $o }; $null", bashMode: false);
            command = "$global:__rows";
            bashMode = false;
        }
        else
        {
            for (int i = 0; i < rows; i++) File.WriteAllText(Path.Combine(dir, $"file-{i:D5}.txt"), "");
            // Quoted, as bash needs a Windows path to be: unquoted, each backslash escapes the next character, so
            // `ls C:\Users\...\dir` lists `C:Users...dir`, which does not exist, and every ls case counted 0 rows.
            command = workload == "gci" ? $"Get-ChildItem -LiteralPath '{dir}'" : $"ls '{dir}'";
            bashMode = workload != "gci";
            // The producer alone, timed where it runs.
            var producer = workload == "gci" ? command : $"Invoke-BashLs '{dir}'";
            var only = await RunToCompletion(client, wire, sessionId,
                $"[int](Measure-Command {{ $null = @({producer}) }}).TotalMilliseconds", bashMode: false);
            Report($"ROWBENCH workload={workload}-only rows={rows} producerMs={only}");
        }

        // Twice: the first pass of whichever case runs first pays the process's JIT and the converters' warm-up, which
        // read as the cost of that case's mode. The modes alternate over four passes; compare passes 3 and 4.
        for (var pass = 1; pass <= 4; pass++)
        {
        var mode = pass % 2 == 1 ? batches : !batches;
        if (!s_warmed)
        {
            // Once per process, both modes, before anything is measured: tiered JIT otherwise favours whichever cases
            // run late (the order is xUnit's), which read as a difference between the modes.
            await RunToCompletion(client, wire, sessionId,
                "$global:__warm = foreach ($i in 1..10000) { $o = [pscustomobject]@{ Name = \"w$i\"; FullPath = \"/w/$i\"; " +
                "IsDirectory = $false; IsSymlink = $false; SizeBytes = [long]$i; Permissions = '-rw-r--r--'; LinkCount = 1; " +
                "Owner = 'b'; Group = 'b'; LastModified = [datetime]'2026-11-30'; AccessTime = [datetime]'2026-11-30'; " +
                "BirthTime = [datetime]'2026-11-30'; BashText = '' }; $o.PSObject.TypeNames.Insert(0, 'PsBash.LsEntry'); $o }; $null",
                bashMode: false);
            for (var w = 0; w < 3; w++)
                foreach (var warmMode in new[] { false, true })
                {
                    wire.Reset();
                    var warmId = await Exec(client, wire, sessionId, "$global:__warm", false, warmMode);
                    await wire.Complete(warmId).WaitAsync(Bound);
                }
            s_warmed = true;
        }

        wire.Reset();
        var start = Stopwatch.GetTimestamp();
        var executionId = await Exec(client, wire, sessionId, command, bashMode, mode);
        await wire.Complete(executionId).WaitAsync(Bound);
        var end = Stopwatch.GetTimestamp();

        Assert.Equal(rows, wire.Rows);
        var line = $"ROWBENCH workload={workload} rows={rows} batches={mode} pass={pass} " +
                   $"firstRowMs={Ms(start, wire.FirstRowAt):F0} lastRowMs={Ms(start, wire.LastRowAt):F0} " +
                   $"completeMs={Ms(start, end):F0} rowFrames={wire.RowFrames} wireKB={wire.Bytes / 1024} " +
                   $"perRowUs={Ms(start, wire.LastRowAt) * 1000 / rows:F1} rowsPerSec={rows / Ms(start, wire.LastRowAt) * 1000:F0}";
        Report(line);
        }
    }

    /// <summary>What reading each member of a file costs, and the conversion as a whole, on fresh <c>FileInfo</c>s each time.</summary>
    [Fact]
    public void MemberCosts()
    {
        const int files = 500;
        var dir = Path.Combine(_root, "members");
        Directory.CreateDirectory(dir);
        for (var i = 0; i < files; i++) File.WriteAllText(Path.Combine(dir, $"file-{i:D5}.txt"), "");
        using var host = new PowerShellHost("RowMembers");
        using var _ = new DefaultRunspaceScope(host.GetRunspace());

        List<PSObject> Fresh()
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = host.GetRunspace();
            return ps.AddCommand("Get-ChildItem").AddParameter("LiteralPath", dir).Invoke().ToList();
        }

        double PerRowUs(Action<PSObject> read)
        {
            foreach (var o in Fresh()) read(o); // JIT and the type tables
            var rows = Fresh();
            var start = Stopwatch.GetTimestamp();
            foreach (var o in rows) read(o);
            return Stopwatch.GetElapsedTime(start).TotalMicroseconds / rows.Count;
        }

        Report($"ROWMEMBER convert us={PerRowUs(o => PowerShellExecutionEngine.ConvertToObjectData(o, [])):F0}");
        Report($"ROWMEMBER convert-listing us={PerRowUs(o => PowerShellExecutionEngine.ConvertToObjectData(o, [], listingRow: true)):F0}");
        Report($"ROWMEMBER (walk only) us={PerRowUs(o => { foreach (var p in o.Properties) GC.KeepAlive(p.Name); }):F0}");
        foreach (var name in Fresh()[0].Properties.Where(p => p.IsGettable && !p.Name.StartsWith("PS", StringComparison.Ordinal)).Select(p => p.Name).ToList())
            Report($"ROWMEMBER {name} us={PerRowUs(o => { try { GC.KeepAlive(o.Properties[name]?.Value?.ToString()); } catch { /* as the conversion does */ } }):F1}");
    }

    private void Report(string line)
    {
        _out.WriteLine(line);
        Console.WriteLine(line);
        ProbeReport.Append("row-path.txt", [line]);
    }

    private static double Ms(long from, long to) => to == 0 ? -1 : Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;

    private async Task<JsonElement> Call(ServerClient client, RowWire wire, string method, object payload)
    {
        var id = Interlocked.Increment(ref _nextId);
        var reply = wire.Reply(id);
        await _handler.HandleAsync(method, client,
            new JsonRpcRequest(id, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None)
            .WaitAsync(Bound);
        return await reply.WaitAsync(Bound);
    }

    private async Task<string> Exec(ServerClient client, RowWire wire, string sessionId, string command, bool bashMode,
        bool objectBatches = false)
    {
        // As the window asks.
        var reply = await Call(client, wire, "sm.exec", new { sessionId, command, bashMode, objectBatches, rows = "listing" });
        Assert.True(reply.TryGetProperty("result", out var result), $"sm.exec refused: {reply}");
        return result.GetProperty("executionId").GetString()!;
    }

    /// <summary>Runs a setup command; returns its last text output.</summary>
    private async Task<string?> RunToCompletion(ServerClient client, RowWire wire, string sessionId, string command,
        bool bashMode)
    {
        var executionId = await Exec(client, wire, sessionId, command, bashMode);
        await wire.Complete(executionId).WaitAsync(Bound);
        return wire.LastText;
    }

    /// <summary>
    /// A client's write side that counts rows without parsing every row frame: a frame is classified by the method in
    /// its first bytes, and only replies, text, completions and batch frames (few) are parsed.
    /// </summary>
    private sealed class RowWire : Stream
    {
        private readonly object _lock = new();
        private readonly MemoryStream _line = new();
        private readonly Dictionary<long, TaskCompletionSource<JsonElement>> _replies = new();
        private readonly Dictionary<string, TaskCompletionSource> _completes = new();
        private readonly HashSet<string> _completed = new();

        public long Bytes;
        public int Rows;
        public int RowFrames;
        public long FirstRowAt;
        public long LastRowAt;
        public string? LastText;

        public void Reset()
        {
            lock (_lock) { Bytes = 0; Rows = 0; RowFrames = 0; FirstRowAt = 0; LastRowAt = 0; }
        }

        public Task<JsonElement> Reply(long id)
        {
            lock (_lock)
            {
                var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                _replies[id] = tcs;
                return tcs.Task;
            }
        }

        public Task Complete(string executionId)
        {
            lock (_lock)
            {
                if (_completed.Contains(executionId)) return Task.CompletedTask;
                if (!_completes.TryGetValue(executionId, out var tcs))
                    _completes[executionId] = tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return tcs.Task;
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Append(buffer.AsSpan(offset, count));

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            Append(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Append(buffer.Span);
            return ValueTask.CompletedTask;
        }

        private static readonly byte[] RowMethod = Encoding.UTF8.GetBytes("\"method\":\"sm.object\"");
        private static readonly byte[] BatchMethod = Encoding.UTF8.GetBytes("\"method\":\"sm.objects\"");

        private void Append(ReadOnlySpan<byte> data)
        {
            lock (_lock)
            {
                Bytes += data.Length;
                while (data.Length > 0)
                {
                    var nl = data.IndexOf((byte)'\n');
                    if (nl < 0) { _line.Write(data); return; }
                    _line.Write(data[..nl]);
                    data = data[(nl + 1)..];
                    Frame(_line.GetBuffer().AsSpan(0, (int)_line.Length));
                    _line.SetLength(0);
                }
            }
        }

        private static readonly byte[] ActionsRef = Encoding.UTF8.GetBytes("\"actionsRef\":[");

        /// <summary>Rows in an sm.objects frame, from its <c>actionsRef</c> array (one number per row); -1 if absent.</summary>
        private static int CountRefs(ReadOnlySpan<byte> frame)
        {
            var at = frame.IndexOf(ActionsRef);
            if (at < 0) return -1;
            var rest = frame[(at + ActionsRef.Length)..];
            var end = rest.IndexOf((byte)']');
            if (end <= 0) return 0;
            return rest[..end].Count((byte)',') + 1;
        }

        private void Frame(ReadOnlySpan<byte> frame)
        {
            if (frame.Length == 0) return;
            var head = frame[..Math.Min(frame.Length, 80)];
            if (head.IndexOf(RowMethod) >= 0)
            {
                Row(1);
                return;
            }
            if (head.IndexOf(BatchMethod) >= 0 && CountRefs(frame) is int n and >= 0)
            {
                // Counted from the row refs without parsing the frame: the probe reads on the daemon's write path,
                // and a full parse there charged the batch for the reader's work (per-row frames are not parsed).
                Row(n);
                return;
            }
            using var doc = JsonDocument.Parse(frame.ToArray());
            var root = doc.RootElement;
            if (head.IndexOf(BatchMethod) >= 0)
            {
                Row(root.GetProperty("params").GetProperty("data").GetArrayLength());
                return;
            }
            if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                && !root.TryGetProperty("method", out _))
            {
                if (_replies.Remove(id.GetInt64(), out var tcs)) tcs.TrySetResult(root.Clone());
                return;
            }
            if (!root.TryGetProperty("method", out var m) || !root.TryGetProperty("params", out var p)) return;
            switch (m.GetString())
            {
                case "sm.output":
                    LastText = p.GetProperty("output").GetProperty("content").GetString()?.Trim();
                    break;
                case "sm.complete":
                    var executionId = p.GetProperty("executionId").GetString()!;
                    _completed.Add(executionId);
                    if (_completes.Remove(executionId, out var done)) done.TrySetResult();
                    break;
            }
        }

        private void Row(int n)
        {
            var now = Stopwatch.GetTimestamp();
            if (Rows == 0) FirstRowAt = now;
            LastRowAt = now;
            Rows += n;
            RowFrames++;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
    }
}
