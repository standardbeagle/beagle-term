using System.Net;
using Xunit;
using BeagleTerm.PowerShell.Api;

namespace BeagleTerm.Tests.PowerShell.Api;

/// <summary>
/// Response-body bounds (size cap, read deadline), byte-bounded history, and header merging.
/// </summary>
[Trait("Category", "Api")]
public class ApiServiceBoundsTests
{
    private static readonly TimeSpan TestBound = TimeSpan.FromSeconds(30);

    private static ApiRequest Get(string uri = "https://api.example.com/x", Dictionary<string, string>? headers = null) =>
        new() { Method = "GET", Uri = uri, Headers = headers ?? new() };

    [Fact]
    public async Task EndlessBody_FailsWithSizeLimitError_AndDoesNotHang()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new EndlessStream()),
        });
        using var sut = new ApiService(handler) { MaxBodyBytes = 64 * 1024 };

        var response = await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(0, response.StatusCode);
        Assert.Contains("limit", response.StatusDescription, StringComparison.OrdinalIgnoreCase);
        Assert.Null(response.RawBody);
    }

    [Fact]
    public async Task DeclaredOversizeContentLength_FailsFast()
    {
        using var handler = new StubHandler(_ =>
        {
            var content = new ByteArrayContent(new byte[2048]);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var sut = new ApiService(handler) { MaxBodyBytes = 1024 };

        var response = await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(0, response.StatusCode);
        Assert.Contains("exceeds", response.StatusDescription);
    }

    [Fact]
    public async Task BodyAtLimit_IsReturnedIntact()
    {
        var payload = new string('a', 1024);
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload),
        });
        using var sut = new ApiService(handler) { MaxBodyBytes = 1024 };

        var response = await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(payload, response.RawBody);
    }

    [Fact]
    public async Task StalledBody_FailsAtReadDeadline()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream()),
        });
        using var sut = new ApiService(handler) { BodyReadTimeout = TimeSpan.FromMilliseconds(200) };

        var response = await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(0, response.StatusCode);
        Assert.Contains("not completed", response.StatusDescription);
    }

    [Fact]
    public async Task CallerCancellation_StillPropagates()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream()),
        });
        using var sut = new ApiService(handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.SendAsync(Get(), cts.Token).WaitAsync(TestBound));
    }

    [Fact]
    public async Task History_IsBoundedByBytes_KeepingNewest()
    {
        var payload = new string('x', 1000); // ~2000 estimated bytes per entry
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload),
        });
        using var sut = new ApiService(handler) { MaxHistoryBytes = 5000 };

        for (var i = 0; i < 10; i++)
            await sut.SendAsync(Get()).WaitAsync(TestBound);

        var history = sut.GetHistory();
        Assert.InRange(history.Count, 1, 2);
        Assert.Equal(9, history[^1].Id);
    }

    [Fact]
    public async Task RequestHeader_ReplacesSessionDefault_CaseInsensitively()
    {
        HttpRequestMessage? seen = null;
        using var handler = new StubHandler(r =>
        {
            seen = r;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var sut = new ApiService(handler);
        sut.CreateSession("s", "https://api.example.com",
            defaultHeaders: new() { ["X-Env"] = "default", ["X-Keep"] = "keep" });

        await sut.SendAsync(new ApiRequest
        {
            Method = "GET",
            Uri = "/x",
            SessionName = "s",
            Headers = new() { ["x-env"] = "override" },
        }).WaitAsync(TestBound);

        Assert.NotNull(seen);
        Assert.Equal(new[] { "override" }, seen!.Headers.GetValues("X-Env"));
        Assert.Equal(new[] { "keep" }, seen.Headers.GetValues("X-Keep"));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    /// <summary>Yields data forever, as a misbehaving server streaming without end would.</summary>
    private sealed class EndlessStream : ReadOnlyStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            buffer.Span.Fill((byte)'a');
            return new ValueTask<int>(buffer.Length);
        }
    }

    /// <summary>Sends a few bytes, then goes silent until cancelled.</summary>
    private sealed class StallingStream : ReadOnlyStream
    {
        private bool _sent;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_sent)
            {
                _sent = true;
                buffer.Span[0] = (byte)'a';
                return 1;
            }
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    private abstract class ReadOnlyStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
