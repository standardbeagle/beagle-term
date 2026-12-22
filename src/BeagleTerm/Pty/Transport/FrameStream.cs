using System.Text;

namespace BeagleTerm.Pty.Transport;

/// <summary>The reader a <see cref="SessionBridge"/> takes its frames from.</summary>
internal static class FrameStream
{
    public static StreamReader Reader(Stream stream, int bufferSize = 65536) => new(stream, Encoding.UTF8, bufferSize: bufferSize);
}
