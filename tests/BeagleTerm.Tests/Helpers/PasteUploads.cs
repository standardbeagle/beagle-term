using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Helpers;

/// <summary>Drives an upload that has begun through the requests a window sends.</summary>
internal static class PasteUploads
{
    internal static void Finish(PasteRpcHandler paste, string uploadId, byte[] bytes)
    {
        Append(paste, uploadId, 0, bytes);
        End(paste, uploadId);
    }

    internal static void Append(PasteRpcHandler paste, string uploadId, long offset, byte[] bytes) =>
        Assert.True(Call(paste, PasteFileMethods.Append, new { uploadId, offset, data = Convert.ToBase64String(bytes) }).TryGetProperty("result", out _));

    internal static void End(PasteRpcHandler paste, string uploadId) =>
        Assert.True(Call(paste, PasteFileMethods.End, new { uploadId }).TryGetProperty("result", out _));

    internal static bool GiveUp(PasteRpcHandler paste, string uploadId) =>
        Call(paste, PasteFileMethods.Abort, new { uploadId }).GetProperty("result").GetProperty("aborted").GetBoolean();

    private static JsonElement Call(PasteRpcHandler paste, string method, object parameters)
    {
        using var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, JsonSerializer.SerializeToNode(parameters)!.AsObject()))!;
#pragma warning disable xUnit1031 // no test context to block: the handler runs on the pool
        Task.Run(() => paste.HandleAsync(method, client, request, CancellationToken.None)).GetAwaiter().GetResult();
#pragma warning restore xUnit1031
        return JsonDocument.Parse(output.ToArray()).RootElement.Clone();
    }
}
