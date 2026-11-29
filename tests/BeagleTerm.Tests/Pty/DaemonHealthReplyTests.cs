using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// One reader for a daemon's <c>health</c> reply. The local bridge read it with
/// <c>GetProperty("status")</c> and so threw a raw JSON exception on a reply of an unknown shape;
/// the remote verify called <c>GetString()</c> on a <c>reason</c> of any kind. Every shape is now a
/// verdict, and the local bridge refuses with a typed exception.
/// </summary>
public sealed class DaemonHealthReplyTests
{
    private static JsonElement? Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void Ok_IsReady_WithInstanceId()
    {
        var reply = DaemonHealthReply.Read(Json("""{"status":"ok","instanceId":"abc"}"""));
        Assert.Equal(DaemonHealthVerdict.Ready, reply.Verdict);
        Assert.Equal("abc", reply.InstanceId);
    }

    [Theory]
    [InlineData("""{"instanceId":"abc"}""")]
    [InlineData("""{"status":7}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""null""")]
    public void UnknownShapes_AreMalformed_NotAThrow(string json)
    {
        Assert.Equal(DaemonHealthVerdict.Malformed, DaemonHealthReply.Read(Json(json)).Verdict);
    }

    [Fact]
    public void NoResult_IsMalformed()
        => Assert.Equal(DaemonHealthVerdict.Malformed, DaemonHealthReply.Read(null).Verdict);

    [Fact]
    public void NotReady_WithANonStringReason_StillReads()
    {
        var reply = DaemonHealthReply.Read(Json("""{"status":"starting","reason":{"code":3}}"""));
        Assert.Equal(DaemonHealthVerdict.NotReady, reply.Verdict);
        Assert.Equal("starting", reply.Status);
        Assert.Equal("unknown", reply.Reason);
    }

    [Fact]
    public void LocalBridge_RefusesAnUnknownShape_WithATypedRefusal()
    {
        var reply = DaemonHealthReply.Read(Json("""{"instanceId":"abc"}"""));
        var ex = Assert.Throws<DaemonHealthRefusedException>(() => LocalSessionBridge.ThrowUnlessReady(reply));
        Assert.Equal(DaemonHealthVerdict.Malformed, ex.Reply.Verdict);
    }

    [Fact]
    public void LocalBridge_AcceptsReady()
        => LocalSessionBridge.ThrowUnlessReady(DaemonHealthReply.Read(Json("""{"status":"ok"}""")));
}
