using System.IO.Compression;
using BeagleTerm.Mosh;
using Xunit;

namespace BeagleTerm.Tests.Mosh;

/// <summary>What arrives from the network: only what is sealed and well-formed gets in, and nothing takes more than its bound.</summary>
public class MoshWireTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();

    [Fact]
    public void A_datagram_is_taken_once_in_any_order_and_only_from_the_other_end()
    {
        using var server = new MoshSealer(Key, server: true);
        using var client = new MoshSealer(Key);
        var sent = Enumerable.Range(0, 100).Select(i => server.Seal([(byte)i])).ToArray();

        Assert.Equal([1], client.Open(sent[1], out var newest));
        Assert.True(newest);
        Assert.Equal([0], client.Open(sent[0], out newest));
        Assert.False(newest);
        Assert.Null(client.Open(sent[0], out _));
        Assert.Null(client.Open(sent[1], out _));
        Assert.Equal([99], client.Open(sent[99], out _));
        Assert.Equal([36], client.Open(sent[36], out _));
        Assert.Null(client.Open(sent[35], out _)); // too far behind to tell whether it was taken
        Assert.Null(client.Open(client.Seal([1]), out _)); // our own, sent back
    }

    [Fact]
    public void A_changed_or_cut_datagram_is_refused_and_uses_up_nothing()
    {
        using var server = new MoshSealer(Key, server: true);
        using var client = new MoshSealer(Key);
        var good = server.Seal("hello"u8);
        for (var i = 0; i < good.Length; i++)
        {
            var changed = good.ToArray();
            changed[i] ^= 0x40;
            Assert.Null(client.Open(changed, out _));
            Assert.Null(client.Open(good.AsSpan(0, i), out _));
        }
        Assert.Equal("hello"u8.ToArray(), client.Open(good, out _));
    }

    [Fact]
    public void A_used_up_key_seals_nothing_more()
    {
        using var client = new MoshSealer(Key);
        client.Sealed = MoshSealer.MaxDatagrams;
        Assert.Throws<InvalidOperationException>(() => client.Seal([1]));
    }

    [Theory]
    [InlineData("4NeCCgvZFe2RnPgrcU1PQw", true)]
    [InlineData("4NeCCgvZFe2RnPgrcU1PQ", false)]
    [InlineData("4NeCCgvZFe2RnPgrcU1PQw==", false)]
    [InlineData("4NeCCgvZFe2RnPgrcU1P w", false)]
    [InlineData("4NeCCgvZFe2RnPgrcU1P!w", false)]
    [InlineData("", false)]
    public void A_key_is_22_base64_characters(string text, bool ok) =>
        Assert.Equal(ok, MoshSealer.TryReadKey(text, new byte[16]));

    [Fact]
    public void A_message_survives_its_own_packing()
    {
        var message = new MoshInstruction(1, ulong.MaxValue, 300, 1, [1, 2, 3]);
        var read = MoshInstruction.Unpack(message.Pack());
        Assert.Equal((message.From, message.To, message.Ack, message.Forget), (read.From, read.To, read.Ack, read.Forget));
        Assert.Equal(message.Diff, read.Diff);
    }

    [Fact]
    public void A_message_that_unpacks_to_too_much_is_given_up_on_the_way()
    {
        var bomb = Zip(new byte[256 * 1024 * 1024]);
        Assert.True(bomb.Length < MoshInstruction.MaxPacked);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<MoshFormatException>(() => MoshInstruction.Unpack(bomb));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4 * MoshInstruction.MaxUnpacked);
    }

    [Fact]
    public void Broken_protobuf_and_random_bytes_only_ever_break_the_format()
    {
        byte[][] broken =
        [
            [0x0a, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x01], // a length of 2^64 - 1
            [0x0a, 0xff, 0xff, 0xff, 0xff, 0x07],                               // of 2^31 - 1
            [0x0a, 0x05, 0x01],                                                 // beyond the end
            [0x08], [0x80], [0x00, 0x00], [0x0b], [0x0f], [0x09, 1, 2],
            [0x08, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x7f], // a number of 70 bits
        ];
        foreach (var bytes in broken) Assert.Throws<MoshFormatException>(() => MoshHostChange.Read(bytes));

        var random = new Random(7);
        for (var i = 0; i < 20_000; i++)
        {
            var bytes = new byte[random.Next(0, 64)];
            random.NextBytes(bytes);
            Tolerates(() => MoshHostChange.Read(bytes));
            Tolerates(() => MoshInstruction.Unpack(bytes));
            Tolerates(() => MoshInstruction.Unpack(Zip(bytes)));
            Tolerates(() => MoshPart.Read(bytes));
        }

        static void Tolerates(Action read) { try { read(); } catch (MoshFormatException) { } }
    }

    [Fact]
    public void A_stream_that_wants_a_dictionary_only_breaks_the_format() =>
        Assert.Throws<MoshFormatException>(() => MoshInstruction.Unpack([0x78, 0xbb, 1, 2, 3, 4, 5, 6]));

    [Fact]
    public void Another_protocol_version_is_refused() =>
        Assert.Throws<MoshFormatException>(() => MoshInstruction.Unpack(Zip([0x08, 0x03])));

    [Fact]
    public void Parts_come_together_in_any_order_and_twice()
    {
        var message = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();
        var parts = MoshPart.Split(message, 9, 1, 2).Select(p => MoshPart.Read(p.Write())).ToArray();
        Assert.Equal(5, parts.Length);
        Assert.All(parts, p => Assert.True(p.Data.Length <= MoshPart.MaxData));

        var assembler = new MoshAssembler();
        foreach (var i in new[] { 4, 1, 1, 0, 3 }) Assert.Null(assembler.Add(parts[i]));
        Assert.Equal(message, assembler.Add(parts[2]));

        Assert.Null(assembler.Add(parts[0]));
        var next = MoshPart.Split([7], 10, 1, 2).Single();
        Assert.Equal([7], assembler.Add(next)); // a newer message drops the half of the older
        Assert.Null(assembler.Add(parts[1]));
    }

    [Fact]
    public void Parts_can_not_pile_up_without_end()
    {
        var assembler = new MoshAssembler();
        Assert.Throws<MoshFormatException>(() => assembler.Add(new MoshPart(0, 0, 1, MoshAssembler.MaxParts, false, new byte[1])));
        assembler.Add(new MoshPart(0, 0, 2, 5, true, new byte[1]));
        Assert.Throws<MoshFormatException>(() => assembler.Add(new MoshPart(0, 0, 2, 6, false, new byte[1])));
        assembler.Add(new MoshPart(0, 0, 3, 5, false, new byte[1]));
        Assert.Throws<MoshFormatException>(() => assembler.Add(new MoshPart(0, 0, 3, 4, true, new byte[1])));
        Action pileUp = () =>
        {
            for (ushort i = 0; i < MoshAssembler.MaxParts; i++) assembler.Add(new MoshPart(0, 0, 4, i, false, new byte[2048]));
        };
        Assert.Throws<MoshFormatException>(pileUp);
    }

    internal static byte[] Zip(byte[] data)
    {
        using var to = new MemoryStream();
        using (var z = new ZLibStream(to, CompressionLevel.SmallestSize)) z.Write(data);
        return to.ToArray();
    }
}
