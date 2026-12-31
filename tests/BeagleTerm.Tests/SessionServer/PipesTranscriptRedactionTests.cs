using System.Text;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A pipes process's persisted transcript must hold what the ring holds — with the daemon's leased
/// secrets replaced (docs/design/secrets/SPEC.md §7.1).
///
/// <para>
/// The pump redacted inside <c>Append</c>, but the read loop then mirrored its own RAW buffer into
/// the transcript: a /claude chat that printed a leased key showed the placeholder live and wrote
/// the plaintext to disk, where <c>process.transcript</c> served it back after a restart.
/// </para>
/// <para>
/// Serial: it leases into the process-wide <see cref="SecretLeaseCache.Process"/>, which a parallel
/// test leasing with <c>replace: true</c> would wipe mid-run.
/// </para>
/// </summary>
[Collection("ProcessEnvironment")]
public class PipesTranscriptRedactionTests
{
    /// <summary>A place in the stream is stored only with bytes that reach it: a crash there would otherwise lose the held-back ones.</summary>
    [Fact]
    public void AChunk_IsStoredWithItsPlace_UnlessThePossibleStartOfASecretIsHeldBack()
    {
        const string name = "PIPES_TRANSCRIPT_PLACE_TEST";
        var token = "tok-" + Guid.NewGuid().ToString("N");
        SecretLeaseCache.Process.Lease([new SecretLease(name, [], token, SecretDelivery.Auto, DateTimeOffset.MaxValue)], replace: false);
        try
        {
            var pump = new PtyOutputPump("Process test", hasScreen: false, 80, 24, 1 << 20, 1024,
                new OutputNotificationFrame("process.output", "processId", "test"));
            var stored = new List<(string Text, long? Through)>();
            pump.Stored = (bytes, through, _) => stored.Add((Encoding.UTF8.GetString(bytes), through));
            long at = 0;
            void Feed(string text)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                pump.Append(bytes, bytes.Length, at += bytes.Length);
            }

            Feed("one\n");
            Assert.Equal(("one\n", at), Assert.Single(stored));
            Feed("two" + token[..10]);
            Assert.Null(stored[^1].Through);
            Assert.Null(pump.CheckpointPipe());
            Feed(token[10..] + "\n");
            Assert.Equal(at, stored[^1].Through);
            Assert.DoesNotContain(token, string.Concat(stored.Select(s => s.Text)));
        }
        finally { SecretLeaseCache.Process.Revoke([name]); }
    }

    [Fact]
    public async Task ALeasedSecret_NeverReachesThePersistedTranscript()
    {
        const string name = "PIPES_TRANSCRIPT_REDACTION_TEST";
        var canary = "sk-canary-" + Guid.NewGuid().ToString("N");
        SecretLeaseCache.Process.Lease(
            [new SecretLease(name, [], canary, SecretDelivery.Auto, DateTimeOffset.MaxValue)], replace: false);

        using var temp = TestTempDir.Create("pipes");
        var root = temp.File("root");
        var pty = new OnceThenOpenPty(Encoding.UTF8.GetBytes($"{{\"type\":\"x\",\"key\":\"{canary}\"}}\n"));
        var model = new ProcessModel
        {
            Id = "p-redact", SessionManagerId = "sm", Kind = ProcessKind.Pty,
            Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow,
        };
        var process = new ManagedProcess(model, pty, onExited: null, hasScreen: false);
        try
        {
            await using var store = new TranscriptStore(root);
            process.BindTranscriptPersistence(store, new TranscriptHeader());
            process.AttachAndStartReading(null);

            RecoveredTranscript? loaded = null;
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (DateTime.UtcNow < deadline)
            {
                await store.FlushAsync();
                loaded = await store.LoadAsync(ManagedProcess.TranscriptKind, model.Id);
                if (loaded is { Lines.Count: > 0 }) break;
                await Task.Delay(20);
            }

            Assert.NotNull(loaded);
            var text = string.Concat(loaded!.Lines.Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l))));
            Assert.Contains("\"type\":\"x\"", text);
            Assert.DoesNotContain(canary, text);
        }
        finally
        {
            process.Dispose();
            SecretLeaseCache.Process.Revoke([name]);
        }
    }

    /// <summary>
    /// A live process token (<see cref="ProcessTokens"/>) a pipes process prints never reaches its persisted
    /// transcript, which <c>process.transcript</c> serves to any client.
    /// </summary>
    [Fact]
    public async Task ALiveProcessToken_NeverReachesThePersistedTranscript()
    {
        var model = new ProcessModel
        {
            Id = "p-token-" + Guid.NewGuid().ToString("N"), SessionManagerId = "sm", Kind = ProcessKind.Pty,
            Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow,
        };
        var token = ProcessTokens.Issue(model.Id);
        using var temp = TestTempDir.Create("pipes");
        var root = temp.File("root");
        var pty = new OnceThenOpenPty(Encoding.UTF8.GetBytes($"{{\"type\":\"x\",\"env\":\"BEAGLE_PROCESS_TOKEN={token}\"}}\n"));
        var process = new ManagedProcess(model, pty, onExited: null, hasScreen: false);
        try
        {
            await using var store = new TranscriptStore(root);
            process.BindTranscriptPersistence(store, new TranscriptHeader());
            process.AttachAndStartReading(null);

            RecoveredTranscript? loaded = null;
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (DateTime.UtcNow < deadline)
            {
                await store.FlushAsync();
                loaded = await store.LoadAsync(ManagedProcess.TranscriptKind, model.Id);
                if (loaded is { Lines.Count: > 0 }) break;
                await Task.Delay(20);
            }

            Assert.NotNull(loaded);
            var text = string.Concat(loaded!.Lines.Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l))));
            Assert.Contains($"BEAGLE_PROCESS_TOKEN={ProcessTokens.Placeholder}", text);
            Assert.DoesNotContain(token, text);
        }
        finally
        {
            process.Dispose();
            ProcessTokens.Revoke(model.Id);
        }
    }

    /// <summary>Emits one chunk, then reads block until disposed — a live process that printed once.</summary>
    private sealed class OnceThenOpenPty(byte[] first) : IPtyConnection
    {
        private readonly OnceThenBlockStream _reader = new(first);

        public Stream ReaderStream => _reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4244;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() => _reader.Close();
    }

    private sealed class OnceThenBlockStream(byte[] first) : Stream
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sent;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref _sent, 1) == 0)
            {
                first.CopyTo(buffer);
                return first.Length;
            }
            await _closed.Task.WaitAsync(ct);
            return 0;
        }

        public override void Close() { _closed.TrySetResult(); base.Close(); }
        public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}
