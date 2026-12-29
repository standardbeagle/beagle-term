namespace BeagleTerm.SessionServer.PtyHost;

/// <summary>Half of a terminal connection that is no real stream: the reader or the writer overrides its own side.</summary>
internal abstract class OneWayStream(bool reads) : Stream
{
    public override bool CanRead => reads;
    public override bool CanWrite => !reads;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
