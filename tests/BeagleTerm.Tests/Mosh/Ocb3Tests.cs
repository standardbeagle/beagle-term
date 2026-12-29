using System.Security.Cryptography;
using BeagleTerm.Mosh;
using Xunit;

namespace BeagleTerm.Tests.Mosh;

public class Ocb3Tests
{
    private static readonly byte[] Key = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");

    // RFC 7253, appendix A: those without associated data, which Mosh does not use. The plain text is 00 01 02 …
    [Theory]
    [InlineData("BBAA99887766554433221100", 0, "785407BFFFC8AD9EDCC5520AC9111EE6")]
    [InlineData("BBAA99887766554433221103", 8, "45DD69F8F5AAE72414054CD1F35D82760B2CD00D2F99BFA9")]
    [InlineData("BBAA99887766554433221106", 16, "5CE88EC2E0692706A915C00AEB8B2396F40E1C743F52436BDF06D8FA1ECA343D")]
    [InlineData("BBAA99887766554433221109", 24, "221BD0DE7FA6FE993ECCD769460A0AF2D6CDED0C395B1C3CE725F32494B9F914D85C0B1EB38357FF")]
    [InlineData("BBAA9988776655443322110C", 32, "2942BFC773BDA23CABC6ACFD9BFD5835BD300F0973792EF46040C53F1432BCDFB5E1DDE3BC18A5F840B52E653444D5DF")]
    [InlineData("BBAA9988776655443322110F", 40, "4412923493C57D5DE0D700F753CCE0D1D2D95060122E9F15A5DDBFC5787E50B5CC55EE507BCB084E479AD363AC366B95A98CA5F3000B1479")]
    public void The_vectors_of_the_RFC(string nonce, int length, string expected)
    {
        using var ocb = new Ocb3(Key);
        var plain = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();

        var cipher = Seal(ocb, Convert.FromHexString(nonce), plain);

        Assert.Equal(expected, Convert.ToHexString(cipher));
        var opened = new byte[length];
        Assert.True(ocb.Open(Convert.FromHexString(nonce), cipher, opened));
        Assert.Equal(plain, opened);
    }

    // The RFC's vectors end at 40 bytes and one nonce. These two digests are OpenSSL 3's for every length up to 699 with
    // nonces that reach each shift of the offset, and for the largest message.
    [Fact]
    public void Agrees_with_OpenSSL_at_every_length_and_nonce_shift()
    {
        using var ocb = new Ocb3(Key);
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var n = 0; n < 700; n++)
        {
            var nonce = new byte[12];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), (ulong)n * 0x0101010101);
            all.AppendData(Seal(ocb, nonce, Enumerable.Range(0, n).Select(i => (byte)(i * 7 + n)).ToArray()));
        }
        Assert.Equal("18394E64B6C669220E70B2AEB6DB207C5B89A0FF3D8F41104713F64F9405EDED", Convert.ToHexString(all.GetHashAndReset()));

        var largest = Enumerable.Range(0, Ocb3.MaxMessage).Select(i => (byte)(i * 31)).ToArray();
        Assert.Equal("91738D74F4FA7D1CACFFBF167C7BD6DCF0F833F1FC186433622D1EBBC469F8F8",
            Convert.ToHexString(SHA256.HashData(Seal(ocb, [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5], largest))));
    }

    [Fact]
    public void Any_changed_bit_is_refused_and_leaves_nothing_behind()
    {
        using var ocb = new Ocb3(Key);
        var nonce = new byte[12];
        var cipher = Seal(ocb, nonce, "a secret of thirty-three letters.."u8.ToArray());
        for (var bit = 0; bit < cipher.Length * 8; bit++)
        {
            var changed = cipher.ToArray();
            changed[bit / 8] ^= (byte)(1 << bit % 8);
            var opened = new byte[cipher.Length - Ocb3.TagBytes];
            Assert.False(ocb.Open(nonce, changed, opened));
            Assert.All(opened, b => Assert.Equal(0, b));
        }
    }

    private static byte[] Seal(Ocb3 ocb, byte[] nonce, byte[] plain)
    {
        var sealed_ = new byte[plain.Length + Ocb3.TagBytes];
        ocb.Seal(nonce, plain, sealed_);
        return sealed_;
    }
}
