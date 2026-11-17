using BeagleTerm.App;
using Photino.NET;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Photino logs every sent message to the console on the UI thread unless its verbosity is 0
/// (see <see cref="PhotinoLogging"/>). These pin both halves: our default is 0, and Photino at
/// that level really writes nothing — so a Photino upgrade that moves the gate fails here instead
/// of bringing the console writes back.
/// </summary>
// Console.SetOut is process-wide: alone, so no other test's console output lands in the capture.
[Collection("ProcessEnvironment")]
public sealed class PhotinoLoggingTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("junk", 0)]
    [InlineData("-1", 0)]
    [InlineData("4", 0)]
    [InlineData("0", 0)]
    [InlineData("1", 1)]
    [InlineData("3", 3)]
    public void Verbosity_IsOffUnlessAValidLevelIsAskedFor(string? raw, int expected)
    {
        Assert.Equal(expected, PhotinoLogging.VerbosityFrom(raw));
    }

    [Fact]
    public void AtVerbosityZero_SendWebMessageWritesNothingToTheConsole()
    {
        Assert.Empty(CaptureSend(0));
    }

    [Fact]
    public void AtPhotinosDefaultVerbosity_SendWebMessageWritesTheWholeMessage()
    {
        // The default this app must override: the message itself goes to the console.
        Assert.Contains("a-pty-chunk", CaptureSend(new PhotinoWindow().LogVerbosity));
    }

    private static string CaptureSend(int verbosity)
    {
        var window = new PhotinoWindow { LogVerbosity = verbosity };
        var original = Console.Out;
        var capture = new StringWriter();
        Console.SetOut(capture);
        try
        {
            // No native window exists, so Photino logs and then refuses the send.
            Assert.Throws<ApplicationException>(() => window.SendWebMessage("a-pty-chunk"));
        }
        finally
        {
            Console.SetOut(original);
        }
        return capture.ToString();
    }
}
