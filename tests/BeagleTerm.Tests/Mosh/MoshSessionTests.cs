using System.Text;
using BeagleTerm.Mosh;
using Xunit;

namespace BeagleTerm.Tests.Mosh;

public class MoshSessionTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();

    [Fact]
    public void Says_its_size_first_then_what_is_typed()
    {
        using var host = new PretendMoshHost(Key);
        using var session = new MoshSession(Key, 100, 30);
        Deliver(session.Due(0), host);
        session.Type("ls\r"u8);
        Deliver(session.Due(session.NextDue(1)), host);
        Assert.Equal([(100, 30)], host.Sizes);
        Assert.Equal("ls\r"u8.ToArray(), host.Typed.ToArray());
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(30, 2)]
    [InlineData(30, 3)]
    [InlineData(60, 4)]
    [InlineData(60, 5)]
    public void Everything_arrives_once_and_in_order_over_a_bad_network(int lossPercent, int seed)
    {
        var random = new Random(seed);
        using var host = new PretendMoshHost(Key);
        using var session = new MoshSession(Key, 80, 24);
        var wires = new List<(long At, bool ToHost, byte[] Datagram)>();
        void Post(long now, bool toHost, IEnumerable<byte[]> datagrams)
        {
            foreach (var d in datagrams)
            {
                if (random.Next(100) < lossPercent) continue;
                wires.Add((now + random.Next(5, 120), toHost, d));
                if (random.Next(10) == 0) wires.Add((now + random.Next(5, 400), toHost, d));
            }
        }
        StringBuilder typed = new(), printed = new(), shown = new();
        long now = 0;
        for (; now < 600_000; now += 5)
        {
            if (now < 20_000 && now % 50 == 0) { var word = $"w{now} "; typed.Append(word); session.Type(Encoding.ASCII.GetBytes(word)); }
            if (now < 20_000 && now % 35 == 0) { var line = new string('x', random.Next(300)) + now; printed.Append(line); host.Print(Encoding.ASCII.GetBytes(line)); }
            foreach (var wire in wires.Where(w => w.At <= now).ToList())
            {
                wires.Remove(wire);
                if (wire.ToHost) host.Take(wire.Datagram);
                else if (session.Take(wire.Datagram, now) is { } change) shown.Append(Encoding.ASCII.GetString(change.Output));
            }
            Post(now, true, session.Due(now));
            if (now % 100 == 0) Post(now, false, host.Send());
            if (now > 20_000 && session.Unconfirmed == 0 && shown.Length == printed.Length) break;
        }
        Assert.Equal(typed.ToString(), Encoding.ASCII.GetString(host.Typed.ToArray()));
        Assert.Equal(printed.ToString(), shown.ToString());
        Assert.Equal(0, session.Malformed);
        Assert.InRange(now, 0, 60_000);
    }

    [Fact]
    public void After_a_long_silence_what_was_typed_meanwhile_arrives()
    {
        using var host = new PretendMoshHost(Key);
        using var session = new MoshSession(Key, 80, 24);
        Deliver(session.Due(0), host);
        foreach (var d in host.Send()) session.Take(d, 10);
        session.Type("typed in the train"u8);
        var lost = 0;
        for (long now = 11; now < 3_600_000; now = Math.Max(now + 1, session.NextDue(now))) lost += session.Due(now).Count;
        Assert.InRange(lost, 100, 1500); // a sign of life every three seconds, not a flood
        Deliver(session.Due(3_700_000), host);
        Assert.Equal("typed in the train"u8.ToArray(), host.Typed.ToArray());
    }

    [Fact]
    public void A_change_from_a_state_not_held_is_answered_with_the_one_that_is()
    {
        using var host = new PretendMoshHost(Key);
        using var session = new MoshSession(Key, 80, 24);
        Deliver(session.Due(0), host);
        host.Print("one"u8);
        host.Send(); // state 1: lost
        host.Print("two"u8);
        foreach (var d in host.Send(from: 1)) Assert.Null(session.Take(d, 10));
        Assert.Equal(0ul, session.Held);
        Deliver(session.Due(MoshSession.FastestFrame), host);
        Assert.Equal(0ul, host.Got[^1].Ack);
        Assert.Equal("onetwo", Output(host.Send(), session, 20));
    }

    [Fact]
    public void A_host_that_forgot_the_state_held_here_is_asked_for_a_whole_screen()
    {
        using var host = new PretendMoshHost(Key);
        using var session = new MoshSession(Key, 80, 24);
        Deliver(session.Due(0), host);
        host.Print("one"u8);
        host.Send();
        Assert.Equal("one", Output(host.Send(), session, 10)); // held here, but the answer is lost
        host.Send();
        host.ForgetMiddle();
        host.Print("two"u8);

        var shown = "";
        for (long now = 1000; now < 10_000 && !shown.Contains("two"); now += 100)
        {
            Deliver(session.Due(now), host);
            shown += Output(host.Send(), session, now);
        }
        Assert.Equal("\0onetwo", shown);

        Deliver(session.Due(10_100), host);
        host.Print("three"u8);
        Assert.EndsWith("three", Output(host.Send(), session, 10_200));
        Assert.Equal([(80, 24), (80, 23), (80, 24)], host.Sizes);
    }

    [Fact]
    public void Typing_a_lot_goes_in_bounded_messages()
    {
        using var host = new PretendMoshHost(Key);
        using var session = new MoshSession(Key, 80, 24);
        var paste = new byte[200_000];
        new Random(1).NextBytes(paste);
        session.Type(paste);
        for (long now = 0; now < 100_000 && session.Unconfirmed > 0; now += 10)
        {
            var due = session.Due(now);
            Assert.InRange(due.Count, 0, 12);
            Deliver(due, host);
            foreach (var d in host.Send()) session.Take(d, now);
        }
        Assert.Equal(paste, host.Typed.ToArray());
    }

    [Fact]
    public void States_on_their_way_are_few_however_long_nothing_is_confirmed()
    {
        using var session = new MoshSession(Key, 80, 24);
        using var host = new PretendMoshHost(Key);
        for (long now = 0; now < 60_000; now += 10) { session.Type("x"u8); Deliver(session.Due(now), host); }
        Assert.InRange(host.Got.Max(m => m.To), 1ul, (ulong)MoshSession.MaxStates);
    }

    [Fact]
    public void The_end_on_the_host_is_told_and_confirmed()
    {
        using var host = new PretendMoshHost(Key);
        using var session = new MoshSession(Key, 80, 24);
        Deliver(session.Due(0), host);
        foreach (var d in host.SayBye()) session.Take(d, 10);
        Assert.True(session.EndedByHost);
        Deliver(session.Due(MoshSession.FastestFrame), host);
        Assert.Equal(MoshInstruction.Shutdown, host.Got[^1].Ack);
        session.Type("too late"u8);
        Assert.Equal(0, session.Unconfirmed);
    }

    [Fact]
    public void Leaving_is_said_until_it_is_confirmed()
    {
        using var host = new PretendMoshHost(Key);
        using var session = new MoshSession(Key, 80, 24);
        Deliver(session.Due(0), host);
        session.Close();
        var said = 0;
        for (long now = 1; now < 3000; now += 10) said += session.Due(now).Count;
        Assert.InRange(said, 3, 60);
        Deliver(session.Due(4000), host);
        Assert.True(host.ClientLeft);
        foreach (var d in host.Seal(new MoshInstruction(0, 1, MoshInstruction.Shutdown, 0, []))) session.Take(d, 4010);
        Assert.True(session.CloseConfirmed);
    }

    [Fact]
    public void Sealed_nonsense_is_counted_and_changes_nothing()
    {
        using var host = new PretendMoshHost(Key);
        using var session = new MoshSession(Key, 80, 24);
        Assert.Null(session.Take(host.SealRaw([1, 2, 3]), 1));
        Assert.Null(session.Take(host.SealRaw(new MoshPart(0, 0, 1, 0, true, new byte[] { 9, 9, 9 }).Write()), 2));
        foreach (var d in host.Seal(new MoshInstruction(0, 1, 0, 0, [0x0a, 0x7f]))) Assert.Null(session.Take(d, 3));
        Assert.Equal(3, session.Malformed);
        Assert.Equal(0ul, session.Held);
        host.Print("fine"u8);
        Assert.Equal("fine", Output(host.Send(to: 1), session, 4));
    }

    [Fact]
    public void A_host_that_asks_for_answers_without_end_gets_them_no_faster_than_frames()
    {
        using var host = new PretendMoshHost(Key);
        using var session = new MoshSession(Key, 80, 24);
        Deliver(session.Due(0), host);
        var sent = 0;
        for (long now = 1; now <= 1000; now++)
        {
            foreach (var d in host.Seal(new MoshInstruction(77, 78, 0, 0, [1]))) session.Take(d, now); // a state never held
            sent += session.Due(now).Count;
        }
        Assert.InRange(sent, 1, 1000 / MoshSession.FastestFrame);
    }

    [Fact]
    public void Only_so_much_is_unpacked_in_a_second_and_then_it_goes_on()
    {
        using var host = new PretendMoshHost(Key);
        using var session = new MoshSession(Key, 80, 24);
        Deliver(session.Due(0), host);
        var large = MoshHostChange.Write(new byte[3 << 20], null);
        ulong taken = 0;
        for (ulong n = 0; n < 40; n++)
            foreach (var d in host.Seal(new MoshInstruction(taken, taken + 1, 0, 0, large)))
                if (session.Take(d, 10) is not null) taken++;
        Assert.InRange(taken, 2ul, 8ul);
        foreach (var d in host.Seal(new MoshInstruction(taken, taken + 1, 0, 0, large))) session.Take(d, 1010);
        Assert.Equal(taken + 1, session.Held);
        Assert.Equal(0, session.Malformed);
    }

    private static void Deliver(IEnumerable<byte[]> datagrams, PretendMoshHost host) { foreach (var d in datagrams) host.Take(d); }

    private static string Output(IEnumerable<byte[]> datagrams, MoshSession session, long now) =>
        string.Concat(datagrams.Select(d => session.Take(d, now)).Select(c => c is null ? "" : Encoding.ASCII.GetString(c.Output)));
}
