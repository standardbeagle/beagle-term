namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// The output folder of the session server of an earlier commit. With it set, the two-process live upgrade starts from
/// that daemon and the PTY host tests run that build's host, which is what a user's upgrade does and no other test can:
/// both sides of every other one are this build. For a change to what a terminal is started with (its library, say):
/// build <c>src/BeagleTerm.SessionServer</c> at the earlier commit and name its output folder here.
/// </summary>
internal static class EarlierBuild
{
    internal const string Variable = "BEAGLE_TEST_EARLIER_BUILD";

    internal static readonly string? Directory = Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } d ? d : null;
}
