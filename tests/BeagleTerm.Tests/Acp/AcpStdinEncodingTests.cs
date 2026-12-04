using BeagleTerm.Acp;
using Xunit;
using BeagleTerm.Tests.Helpers;

// Deliberately NOT BeagleTerm.Tests.Acp: the fast gate excludes `.Acp.` namespaces wholesale,
// and this is a pure check that must run there (see AGENTS.md, "The fast gate excludes...").
namespace BeagleTerm.Tests.AgentResolver;

/// <summary>
/// An ACP agent's stdin must not begin with a UTF-8 byte-order mark. With
/// <c>Encoding.UTF8</c> it did on Linux, so every agent on a WSL or SSH host read
/// <c>\uFEFF{"jsonrpc"…}</c> as its first line, a strict JSON parser rejected the
/// <c>initialize</c> request, and the handshake timed out with "started but sent nothing".
/// </summary>
public class AcpStdinEncodingTests
{
    [Fact]
    public void StdinEncoding_EmitsNoByteOrderMark()
    {
        Assert.Empty(AcpConnection.StdinEncoding.GetPreamble());
    }

    [SkippableFact]
    public async Task FirstBytesTheAgentReads_AreTheMessage_NotABom()
    {
        // Windows never wrote the mark, so the bytes only prove anything where it did.
        Skip.IfNot(OperatingSystem.IsLinux(), "the BOM was only written to a child's stdin on Linux");

        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        // The "agent" reports the first four bytes it reads, in hex, on stderr — which
        // AcpConnection forwards to its logger — and then stays alive for the request.
        var conn = AcpConnection.Launch(
            "sh", ["-c", "head -c 4 | od -An -tx1 >&2; sleep 10"], cwd: null, logger: lines.Enqueue);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await conn.RequestAsync("initialize", new { }, cts.Token); }
            catch (OperationCanceledException) { /* the stand-in agent never answers */ }

            string? hex = null;
            for (var deadline = DateTime.UtcNow + TestTimeouts.Hang; hex is null && DateTime.UtcNow < deadline;)
            {
                hex = lines.FirstOrDefault(l => l.Contains("agent stderr:"));
                if (hex is null) await Task.Delay(50);
            }

            Assert.NotNull(hex);
            Assert.DoesNotContain("ef bb bf", hex);
            Assert.Contains("7b", hex); // '{' — the message itself is what arrives first
        }
        finally
        {
            conn.Dispose();
        }
    }
}
