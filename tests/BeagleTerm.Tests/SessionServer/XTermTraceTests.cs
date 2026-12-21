using XTerm;
using XTerm.Options;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The emulator's notes on unhandled sequences go to <see cref="XTermTrace.Sink"/> when the host sets one, and
/// nowhere otherwise (they were Debug.WriteLine, which a Debug build on Unix sends to syslog).
/// </summary>
[Collection(XTermTraceSerial.Name)]
public sealed class XTermTraceTests
{
    [Fact]
    public void An_unhandled_osc_is_a_note_for_the_sink_the_host_set()
    {
        var notes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        XTermTrace.Sink = notes.Enqueue;
        try
        {
            var t = new XTermTerminal(new TerminalOptions());
            t.Write("\u001b]7501;x\u0007");
            Assert.Contains("Unknown OSC sequence: 7501", notes);
        }
        finally { XTermTrace.Sink = null; }
    }

    [Fact]
    public void With_no_sink_an_unhandled_osc_is_dropped()
    {
        Assert.Null(XTermTrace.Sink);
        var t = new XTermTerminal(new TerminalOptions());
        t.Write("\u001b]7501;x\u0007");   // nothing to observe but that it does not throw
    }
}

/// <summary>The sink is process-wide: the tests that set it run one at a time.</summary>
[CollectionDefinition(Name)]
public sealed class XTermTraceSerial
{
    public const string Name = "XTermTraceSerial";
}
