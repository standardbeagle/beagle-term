using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// The write side of an in-process <see cref="ServerClient"/>, parsed into JSON-RPC frames as they
/// arrive, so a handler-level test can wait for one specific reply or notification instead of
/// reading "the next line" (which a <c>$/progress</c> heartbeat or an unrelated notification can
/// be). Thread-safe: handlers write from the drain loop while the test reads.
/// </summary>
internal sealed class WireCapture : Stream
{
    private readonly object _lock = new();
    private readonly StringBuilder _pending = new();
    private readonly List<JsonElement> _frames = [];
    private readonly List<(Func<JsonElement, bool> Match, TaskCompletionSource<JsonElement> Done)> _waiters = [];

    /// <summary>A client whose writes land here and whose reads see EOF.</summary>
    public static (ServerClient Client, WireCapture Wire) NewClient()
    {
        var wire = new WireCapture();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(wire, new UTF8Encoding(false)) { AutoFlush = true });
        return (client, wire);
    }

    public IReadOnlyList<JsonElement> Frames
    {
        get { lock (_lock) return _frames.ToArray(); }
    }

    /// <summary>Notifications of <paramref name="method"/> seen so far.</summary>
    public IReadOnlyList<JsonElement> Notifications(string method) =>
        Frames.Where(f => IsNotification(f, method)).Select(f => f.GetProperty("params")).ToArray();

    /// <summary>The first frame (already seen or still to come) matching <paramref name="match"/>.</summary>
    public Task<JsonElement> WaitForAsync(Func<JsonElement, bool> match, TimeSpan timeout)
    {
        lock (_lock)
        {
            foreach (var frame in _frames)
                if (match(frame)) return Task.FromResult(frame);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, tcs));
            return tcs.Task.WaitAsync(timeout);
        }
    }

    /// <summary>The reply to request <paramref name="id"/>.</summary>
    public Task<JsonElement> ReplyAsync(long id, TimeSpan timeout) =>
        WaitForAsync(f => f.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number
            && i.GetInt64() == id && !f.TryGetProperty("method", out _), timeout);

    /// <summary>The params of the first <paramref name="method"/> notification for an execution.</summary>
    public async Task<JsonElement> NotificationAsync(string method, string executionId, TimeSpan timeout) =>
        (await WaitForAsync(f => IsNotification(f, method)
            && f.GetProperty("params").TryGetProperty("executionId", out var e)
            && e.GetString() == executionId, timeout)).GetProperty("params");

    private static bool IsNotification(JsonElement frame, string method) =>
        frame.TryGetProperty("method", out var m) && m.GetString() == method
        && frame.TryGetProperty("params", out _);

    public override void Write(byte[] buffer, int offset, int count) =>
        Append(Encoding.UTF8.GetString(buffer, offset, count));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        Write(buffer, offset, count);
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        Append(Encoding.UTF8.GetString(buffer.Span));
        return ValueTask.CompletedTask;
    }

    private void Append(string text)
    {
        List<TaskCompletionSource<JsonElement>>? fire = null;
        List<JsonElement>? fired = null;
        lock (_lock)
        {
            _pending.Append(text);
            while (true)
            {
                var all = _pending.ToString();
                var newline = all.IndexOf('\n');
                if (newline < 0) break;
                var line = all[..newline].TrimEnd('\r');
                _pending.Remove(0, newline + 1);
                if (line.Length == 0) continue;
                var frame = JsonDocument.Parse(line).RootElement.Clone();
                _frames.Add(frame);
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (!_waiters[i].Match(frame)) continue;
                    (fire ??= []).Add(_waiters[i].Done);
                    (fired ??= []).Add(frame);
                    _waiters.RemoveAt(i);
                }
            }
        }
        if (fire is null) return;
        for (var i = 0; i < fire.Count; i++) fire[i].TrySetResult(fired![i]);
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
