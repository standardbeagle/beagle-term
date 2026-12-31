using System.Text.RegularExpressions;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Tests.Helpers;

/// <summary>The stamps the daemon puts into a <c>/claude</c> chat's stream (<see cref="ChatStamp"/>), for tests of what the CLI wrote.</summary>
internal static partial class ChatStamps
{
    /// <summary>How long one is. They are all of one length.</summary>
    internal static int Length { get; } = ChatStamp.New(TimeProvider.System).Line().Length;

    internal static string Without(string stream) => Stamp().Replace(stream, "");

    [GeneratedRegex("\\{\"type\":\"beagleterm_stamp\"[^\n]*\n")]
    private static partial Regex Stamp();
}
