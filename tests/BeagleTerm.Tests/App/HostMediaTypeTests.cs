using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>The content type a host's daemon names is read, never passed on (<see cref="HostMediaType"/>).</summary>
public sealed class HostMediaTypeTests
{
    [Theory]
    [InlineData("text/html", "text/html")]
    [InlineData("Text/HTML; charset=utf-8", "text/html")]
    [InlineData("image/svg+xml", "image/svg+xml")]
    [InlineData("text/html;charset=\"utf-8\"", "text/html")]
    [InlineData(null, HostMediaType.Unknown)]
    [InlineData("", HostMediaType.Unknown)]
    [InlineData("html", HostMediaType.Unknown)]
    [InlineData("image/png, text/html", HostMediaType.Unknown)]
    [InlineData("application/pdf, text/html", HostMediaType.Unknown)]
    [InlineData("application/pdf;x=1", HostMediaType.Unknown)]
    [InlineData("text/html\r\nX-A: b", HostMediaType.Unknown)]
    [InlineData("text/html\n", HostMediaType.Unknown)]
    [InlineData("text/html;charset=a\r\nX-A: b", HostMediaType.Unknown)]
    [InlineData(" text/html", HostMediaType.Unknown)]
    [InlineData("text/html\0", HostMediaType.Unknown)]
    public void Read_IsOneTypeOrUnknown(string? named, string read) => Assert.Equal(read, HostMediaType.Read(named));

    // The frame that shows a .pdf has no sandbox of its own (viewer-routing.ts): only a real PDF goes without the policy.
    [Fact]
    public void OnlyExactlyPdf_IsServedWithoutTheSandboxPolicy()
    {
        Assert.Null(ViewFileServer.ContentSecurityPolicyFor(HostMediaType.Read("application/pdf")));
        foreach (var named in new[] { "application/pdfx", "application/pdf+html", "application/pdf, text/html", "text/html", "application/xhtml+xml", "image/svg+xml", "x/y" })
        {
            Assert.StartsWith("sandbox", ViewFileServer.ContentSecurityPolicyFor(HostMediaType.Read(named)));
            Assert.StartsWith("sandbox", ViewFileServer.ContentSecurityPolicyFor(named));
        }
    }
}
