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
    [Fact]
    public async Task ALeasedSecret_NeverReachesThePersistedTranscript()
    {
        const string name = "PIPES_TRANSCRIPT_REDACTION_TEST";
        var canary = "sk-canary-" + Guid.NewGuid().ToString("N");
        SecretLeaseCache.Process.Lease(
            [new SecretLease(name, name, canary, SecretDelivery.Auto, DateTimeOffset.MaxValue)], replace: false);

        var root = Path.Combine(Path.GetTempPath(), $"beagle-pipes-redact-{Guid.NewGuid():N}");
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
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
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
        var root = Path.Combine(Path.GetTempPath(), $"beagle-pipes-token-{Guid.NewGuid():N}");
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
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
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
