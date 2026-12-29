using System.Buffers.Binary;
using System.Text.Json.Nodes;
using BeagleTerm.PtyHost.Protocol;
using Xunit;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>
/// The PTY host's wire (docs/design/live-upgrade.md §10): what an older host and a newer daemon must
/// both read the same way. Pure; the live host is exercised in <c>PtyHostTests</c>.
/// </summary>
public sealed class PtyHostProtocolTests
{
    [Fact]
    public async Task Frames_RoundTrip_EachKind()
    {
        var stream = new MemoryStream();
        stream.Write(PtyHostFrames.Control(new JsonObject { ["op"] = "hello", ["req"] = 7 }));
        stream.Write(PtyHostFrames.Output(42, 1L << 40, "abc"u8));
        stream.Write(PtyHostFrames.Input(9, "xyz"u8));
        stream.Position = 0;

        var control = await PtyHostFrames.ReadAsync(stream, CancellationToken.None);
        Assert.Equal(PtyHostProtocol.KindControl, control!.Value.Kind);
        Assert.Equal("hello", control.Value.Control()["op"]!.GetValue<string>());
        Assert.Equal(7, control.Value.Control()["req"]!.GetValue<long>());

        var output = await PtyHostFrames.ReadAsync(stream, CancellationToken.None);
        var (session, offset, data) = output!.Value.Output();
        Assert.Equal(42u, session);
        Assert.Equal(1L << 40, offset);
        Assert.Equal("abc"u8.ToArray(), data.ToArray());

        var input = await PtyHostFrames.ReadAsync(stream, CancellationToken.None);
        var (inSession, inData) = input!.Value.Input();
        Assert.Equal(9u, inSession);
        Assert.Equal("xyz"u8.ToArray(), inData.ToArray());

        Assert.Null(await PtyHostFrames.ReadAsync(stream, CancellationToken.None));
    }

    [Fact]
    public async Task AnOversizedLength_IsRefused_NotAllocated()
    {
        var frame = new byte[5];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, PtyHostProtocol.MaxFrameBytes + 1u);
        await Assert.ThrowsAsync<InvalidDataException>(() => PtyHostFrames.ReadAsync(new MemoryStream(frame), CancellationToken.None));
    }

    [Fact]
    public async Task APipeClosedInsideAFrame_IsAnError_NotAnEmptyFrame()
    {
        var whole = PtyHostFrames.Output(1, 0, "hello"u8);
        await Assert.ThrowsAsync<EndOfStreamException>(() => PtyHostFrames.ReadAsync(new MemoryStream(whole[..^2]), CancellationToken.None));
    }

    [Fact]
    public void UnknownFields_AreIgnored_SoAnOlderReaderKeepsWorking()
    {
        // A newer daemon adds a field; the older host reads the frame and ignores what it does not know.
        var frame = PtyHostFrames.Control(new JsonObject { ["op"] = "resize", ["session"] = 3, ["cols"] = 100, ["rows"] = 30, ["fromTheFuture"] = 800 });
        var parsed = new PtyHostFrame(frame[4], frame[5..]).Control();
        Assert.Equal(100, parsed["cols"]!.GetValue<int>());
        Assert.Equal(3u, parsed["session"]!.GetValue<uint>());
    }

    [Fact]
    public void PipeName_IsPerUserInstanceAndVersion_AndSafe()
    {
        var name = PtyHostProtocol.PipeName("e2e", "DOMAIN\\Jane Doe");
        Assert.Equal($"beagle-ptyhost-domain_jane_doe-e2e-v{PtyHostProtocol.Version}", name);
        Assert.NotEqual(name, PtyHostProtocol.PipeName("dev", "DOMAIN\\Jane Doe"));
        Assert.DoesNotContain('\\', PtyHostProtocol.PipeName("a/b\\c", "u"));
    }

    [Fact]
    public void TheDaemonDrivesEveryHostVersionItSupports()
    {
        // The compatibility promise: a daemon accepts every host protocol from MinVersion up to its own.
        Assert.InRange(PtyHostProtocol.MinVersion, 1, PtyHostProtocol.Version);
    }
}
