using System.Text.Json;
using BeagleTerm.Web;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// Files from a phone (docs/design/web-client/DESIGN.md, "Files"): attaching a file to a terminal's host and saving one
/// from it are the Transfer files scope's alone — off until the user turns it on for the device — here and on a remote
/// host. Typing the attached path is not: it is <c>screen:input</c> / <c>screen:inputAny</c>, held to the typing scopes
/// and the daemon's device rules like every other key. Browsing and viewing a terminal's host are the same scope's
/// reads; saving an opened file needs Full terminal too. The window's own <c>file:*</c> and <c>filetree:*</c> stay on no list.
/// </summary>
public sealed class FileTransferGateTests
{
    private static readonly string[] Phone = [DeviceGate.Observe, DeviceGate.Respond];
    private static readonly string[] WithFiles = [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Files];
    private static readonly string[] Everything = [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Approve, DeviceGate.Terminal, DeviceGate.Agents, DeviceGate.Files];
    private static JsonElement P(object o) => JsonSerializer.SerializeToElement(o);

    public static TheoryData<string> Types => new()
    {
        "files:uploadBegin", "files:uploadChunk", "files:uploadStatus", "files:uploadEnd", "files:uploadAbort", "files:download",
        // The phone's browser and viewer: reads of the kind a download already is.
        "files:locate", "files:list", "files:read", "files:complete",
    };

    [Theory]
    [MemberData(nameof(Types))]
    public void FileTransfer_IsTheFilesScopesAlone_HereAndOnARemoteHost(string type)
    {
        foreach (var payload in new[] { P(new { path = "/work/a" }), P(new { path = "/work/a", sessionManagerId = "host:me@box:22" }) })
        {
            Assert.Equal("scope", DeviceGate.Refuse(Phone, type, payload));
            // Full terminal, Start agents and Approve are not Transfer files: each is granted on its own.
            Assert.Equal("scope", DeviceGate.Refuse([.. Phone, DeviceGate.Terminal, DeviceGate.Agents, DeviceGate.Approve], type, payload));
            Assert.Null(DeviceGate.Refuse(WithFiles, type, payload));
        }
        Assert.True(WebHost.Gate.Allows(type));
        Assert.True(DeviceGate.MaySend(type + ":result"));
        Assert.True(DeviceGate.IsPrivateReply(type + ":result"));
    }

    [Fact]
    public void SavingAnOpenedFile_NeedsFullTerminal_AsWellAsTransferFiles()
    {
        // Writing any file the user can write is as much as typing into a shell: Transfer files alone is not enough.
        foreach (var payload in new[] { P(new { path = "/work/a", content = "x", expectedVersion = "sha256:1" }),
                     P(new { path = "/work/a", content = "x", expectedVersion = "sha256:1", sessionManagerId = "host:me@box:22" }) })
        {
            Assert.Equal("scope", DeviceGate.Refuse(Phone, "files:write", payload));
            Assert.Equal("scope", DeviceGate.Refuse(WithFiles, "files:write", payload));
            Assert.Equal("scope", DeviceGate.Refuse([.. Phone, DeviceGate.Terminal], "files:write", payload));
            Assert.Null(DeviceGate.Refuse([.. WithFiles, DeviceGate.Terminal], "files:write", payload));
        }
        Assert.True(WebHost.Gate.Allows("files:write"));
        Assert.True(DeviceGate.MaySend("files:write:result"));
        Assert.True(DeviceGate.IsPrivateReply("files:write:result"));
    }

    [Fact]
    public void TypingTheAttachedPath_IsStillTyping()
    {
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe, DeviceGate.Files], "screen:input", P(new { processId = "p1", data = "eA==" })));
        Assert.Equal("scope", DeviceGate.Refuse(WithFiles, "screen:inputAny", P(new { processId = "p1", data = "eA==" })));
    }

    [Theory]
    [InlineData("file:read")]
    [InlineData("file:write")]
    [InlineData("file:list")]
    // The window's own file tree: the phone browses through files:list instead.
    [InlineData("filetree:list")]
    [InlineData("filetree:stat")]
    [InlineData("filetree:watch")]
    [InlineData("transfer:download")]
    [InlineData("transfer:upload")]
    [InlineData("transfer:uploadTree")]
    // Saving onto THIS computer is the window's: a phone saves through its own browser.
    [InlineData("files:saveLocal")]
    // A phone's file goes where the host keeps attached files, never into a folder it names.
    [InlineData("files:placeTree")]
    public void EveryOtherFileType_IsOnNoList(string type)
    {
        Assert.NotNull(DeviceGate.Refuse(Everything, type, P(new { path = "/etc/shadow" })));
        Assert.False(WebHost.Gate.Allows(type));
    }

    [Fact]
    public void TheScope_IsKnown_AndSettableFromAWindow()
    {
        Assert.Equal([DeviceGate.Observe, DeviceGate.Files], DeviceGate.Known([DeviceGate.Observe, DeviceGate.Files, "bogus"]));
        Assert.Contains(DeviceGate.Files, BeagleTerm.Web.Auth.WebAuth.SettableScopes);
        Assert.Contains(DeviceGate.Files, BeagleTerm.SessionServer.WebDeviceRpcHandler.SettableScopes);
    }

    [Theory]
    [InlineData("post:answer")]
    [InlineData("notice:answer")]
    [InlineData("surface:action")]
    public void AnAnswerWithFiles_NeedsTransferFiles_AsWellAsAnswering(string type)
    {
        var with = P(new { id = "n1", files = new[] { new { uploadId = "u" } } });
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe, DeviceGate.Respond], type, with));
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe, DeviceGate.Files], type, with));
        Assert.Null(DeviceGate.Refuse(WithFiles, type, with));
        Assert.Null(DeviceGate.Refuse([DeviceGate.Observe, DeviceGate.Respond], type, P(new { id = "n1" })));
    }
}
