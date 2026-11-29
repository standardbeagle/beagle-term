using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The pre-decode bound <c>file.write</c> and <c>sm.modules.install</c> share. The module install
/// decoded first and checked the size of the result, so a frame-sized package (128M chars) cost a
/// ~96 MB allocation before it was refused.
/// </summary>
public class Base64CapTests
{
    [Theory]
    [InlineData(0, 10, true)]
    [InlineData(16, 10, true)]   // 4 * ceil(10 / 3) = 16 chars can hold 10 bytes
    [InlineData(17, 10, false)]
    [InlineData(4, 3, true)]
    [InlineData(8, 3, false)]
    public void Base64FitsCap_IsJudgedFromTheLengthAlone(int chars, long maxBytes, bool fits)
    {
        Assert.Equal(fits, FileRpcHandler.Base64FitsCap(new string('A', chars), maxBytes));
    }

    [Fact]
    public void EveryEncodingOfAnAllowedSize_Fits()
    {
        for (var n = 0; n <= 64; n++)
        {
            var encoded = Convert.ToBase64String(new byte[n]);
            Assert.True(FileRpcHandler.Base64FitsCap(encoded, n), $"{n} bytes");
            if (n > 0) Assert.False(FileRpcHandler.Base64FitsCap(Convert.ToBase64String(new byte[n + 3]), n));
        }
    }
}
