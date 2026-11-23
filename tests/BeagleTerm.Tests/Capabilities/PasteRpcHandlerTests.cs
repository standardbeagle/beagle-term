using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// <c>paste.saveImage</c>: an image pasted into a terminal is written on the daemon's host and its
/// path returned, for the terminal to paste into the program.
/// </summary>
public sealed class PasteRpcHandlerTests : IDisposable
{
    private static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3];

    private readonly string _root = Directory.CreateTempSubdirectory("beagle-paste-").FullName;
    private string Dir => Path.Combine(_root, "pasted-images");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task SaveImage_WritesTheBytesUnderAFreshName_AndAnswersWithItsAbsolutePath()
    {
        var handler = new PasteRpcHandler(Dir);

        var reply = await Dispatch(handler, new { data = Convert.ToBase64String(Png), mimeType = "image/png" });

        var result = reply.GetProperty("result");
        var path = result.GetProperty("path").GetString()!;
        Assert.True(Path.IsPathRooted(path));
        Assert.StartsWith(Path.GetFullPath(Dir), path);
        Assert.EndsWith(".png", path);
        Assert.Equal(Png, await File.ReadAllBytesAsync(path));
        Assert.Equal(Png.Length, result.GetProperty("bytes").GetInt64());
    }

    [Fact]
    public async Task SaveImage_TwoPastesInTheSameSecond_NeverOverwriteEachOther()
    {
        var handler = new PasteRpcHandler(Dir, new FakeTimeProvider(DateTimeOffset.UtcNow));
        var first = await Dispatch(handler, new { data = Convert.ToBase64String(Png), mimeType = "image/png" });
        var second = await Dispatch(handler, new { data = Convert.ToBase64String([9, 9, 9]), mimeType = "image/jpeg" });

        Assert.NotEqual(first.GetProperty("result").GetProperty("path").GetString(),
            second.GetProperty("result").GetProperty("path").GetString());
        Assert.Equal(2, Directory.GetFiles(Dir).Length);
    }

    [Theory]
    [InlineData("image/svg+xml")]
    [InlineData("text/html")]
    [InlineData("")]
    public async Task SaveImage_RefusesATypeItCannotHandOver_AndWritesNothing(string mimeType)
    {
        var reply = await Dispatch(new PasteRpcHandler(Dir), new { data = Convert.ToBase64String(Png), mimeType });

        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(Directory.Exists(Dir));
    }

    [Fact]
    public async Task SaveImage_RefusesAnOversizedImage_BeforeDecodingIt()
    {
        // Not valid base64 at all: refused on its length alone, so nothing was decoded.
        var oversized = new string('!', (PasteRpcHandler.MaxImageBytes / 3 + 2) * 4);

        var reply = await Dispatch(new PasteRpcHandler(Dir), new { data = oversized, mimeType = "image/png" });

        Assert.Contains("larger than", reply.GetProperty("error").GetProperty("message").GetString());
        Assert.False(Directory.Exists(Dir));
    }

    [Fact]
    public async Task SaveImage_RefusesInvalidBase64()
    {
        var reply = await Dispatch(new PasteRpcHandler(Dir), new { data = "not base64!", mimeType = "image/png" });

        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task SaveImage_RemovesPastesOlderThanTheRetention_AndKeepsNewerOnes()
    {
        Directory.CreateDirectory(Dir);
        var old = Path.Combine(Dir, "paste-old.png");
        var recent = Path.Combine(Dir, "paste-recent.png");
        var unrelated = Path.Combine(Dir, "notes.txt");
        foreach (var f in new[] { old, recent, unrelated }) await File.WriteAllBytesAsync(f, [1]);
        var now = DateTimeOffset.UtcNow;
        File.SetLastWriteTimeUtc(old, (now - PasteRpcHandler.Retention - TimeSpan.FromHours(1)).UtcDateTime);
        File.SetLastWriteTimeUtc(recent, (now - TimeSpan.FromDays(1)).UtcDateTime);
        File.SetLastWriteTimeUtc(unrelated, (now - TimeSpan.FromDays(30)).UtcDateTime);

        await Dispatch(new PasteRpcHandler(Dir, new FakeTimeProvider(now)),
            new { data = Convert.ToBase64String(Png), mimeType = "image/png" });

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(unrelated)); // not a paste: never ours to delete
    }

    [Fact]
    public void Composition_AdvertisesThePasteCapability()
    {
        using var composition = CapabilityComposition.Create();
        Assert.IsType<PasteRpcHandler>(composition.Paste);
        Assert.True(DispatchOrdering.HasPolicy(PasteCapabilityMethods.SaveImage));
    }

    private static async Task<JsonElement> Dispatch(PasteRpcHandler handler, object parameters)
    {
        using var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{PasteCapabilityMethods.SaveImage}\",\"params\":{JsonSerializer.Serialize(parameters)}}}";
        await handler.HandleAsync(PasteCapabilityMethods.SaveImage, client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }
}
