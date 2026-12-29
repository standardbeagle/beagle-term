using Porta.Pty;

namespace BeagleTerm.Tests.Helpers;

/// <summary>A pseudo-terminal whose program says nothing and runs until it is killed.</summary>
internal sealed class QuietPty : IPtyConnection
{
    private readonly System.IO.Pipelines.Pipe _output = new();
    private volatile bool _gone;

    public QuietPty() => ReaderStream = _output.Reader.AsStream();
    public Stream ReaderStream { get; }
    public Stream WriterStream { get; } = new MemoryStream();
    public int Pid => 0;
    public int ExitCode => 0;
#pragma warning disable CS0067
    public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
    public void Kill() { _gone = true; _output.Writer.Complete(); }
    public bool WaitForExit(int milliseconds) => _gone;
    public void Resize(int cols, int rows) { }
    public void Dispose() { _gone = true; _output.Writer.Complete(); }
}
