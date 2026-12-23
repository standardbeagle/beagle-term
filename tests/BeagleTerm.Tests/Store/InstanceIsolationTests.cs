using System.Text.RegularExpressions;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// Two copies of the app share everything or share nothing, and <see cref="BeagleTermPaths"/> is
/// where that is decided. Sharing is the default — a second window reconnects to the work already
/// running — and naming an instance opts out of it completely.
/// </summary>
[Collection("LocalServerDiscoveryNamespace")] // mutates BEAGLETERM_INSTANCE, which scopes the socket namespace
public sealed class InstanceIsolationTests
{
    [Fact]
    public void DefaultInstance_KeepsTheHistoricalLocation_SoAnUpgradeOrphansNobody()
    {
        // A machine that configures nothing (this test host points BEAGLE_DATA_DIR at its own root).
        var unconfigured = TestPathSettingsIsolation.Unconfigured();
        Assert.Equal(BeagleTermPaths.ConfigRoot, BeagleTermPaths.DataDirectoryFor(null, unconfigured));
        Assert.Equal(BeagleTermPaths.ConfigRoot, BeagleTermPaths.DataDirectoryFor("", unconfigured));
        Assert.Equal(BeagleTermPaths.ConfigRoot, BeagleTermPaths.DataDirectoryFor("default", unconfigured));
        Assert.Equal(
            Path.Combine(BeagleTermPaths.ConfigRoot, "sessions.db"),
            BeagleTermPaths.SessionDatabasePathFor(null, unconfigured));
    }

    /// <summary>What a test instance allows ends every terminal of it, so no instance a person works in may be one.</summary>
    [Theory]
    [InlineData("e2e", true)]
    [InlineData("e2e-w1", true)]
    [InlineData("e2e-w12", true)]
    [InlineData("ci", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("default", false)]
    [InlineData("dev", false)]
    [InlineData("demo", false)]
    [InlineData("e2e-w", false)]
    [InlineData("e2e-work", false)]
    [InlineData("e2e-w1x", false)]
    [InlineData("my-e2e", false)]
    [InlineData("cid", false)]
    public void IsTestInstance_NamesOnlyTheInstancesTheBrowserTestsRunOn(string? instance, bool expected) =>
        Assert.Equal(expected, BeagleTermPaths.IsTestInstance(instance));

    [Fact]
    public void NamedInstance_GetsItsOwnDatabase()
    {
        var work = BeagleTermPaths.SessionDatabasePathFor("work");
        var play = BeagleTermPaths.SessionDatabasePathFor("play");

        Assert.NotEqual(work, play);
        Assert.NotEqual(BeagleTermPaths.SessionDatabasePathFor(null), work);
        Assert.Contains(Path.Combine("instances", "work"), work);
    }

    /// <summary>
    /// The name becomes a directory component and part of a socket path, so a caller passing a
    /// traversal would otherwise choose where the app writes.
    /// </summary>
    [Theory]
    [InlineData("../../etc", "etc")]
    [InlineData("a/b", "a-b")]
    [InlineData("Work Machine", "work-machine")]
    [InlineData("WORK", "work")]
    [InlineData("  ", "default")]
    [InlineData("...", "default")]
    [InlineData("--", "default")]
    public void Normalize_ReducesANameToSomethingSafeToPutInAPath(string input, string expected)
        => Assert.Equal(expected, BeagleTermPaths.Normalize(input));

    [Fact]
    public void Normalize_ProducesOnlyPathSafeCharacters()
    {
        var normalized = BeagleTermPaths.Normalize("weird:*?name<>|with\"junk");
        Assert.Matches(new Regex("^[a-z0-9._-]+$"), normalized);
        Assert.DoesNotContain(Path.DirectorySeparatorChar, normalized);
        Assert.DoesNotContain(Path.AltDirectorySeparatorChar, normalized);
    }

    /// <summary>
    /// The name lands in a Unix socket path, and <c>sun_path</c> is a hard 108 bytes that fails
    /// <c>bind()</c> rather than truncating — so the cap is correctness, not tidiness.
    /// </summary>
    [Fact]
    public void Normalize_CapsLength_BecauseSunPathDoesNotTruncate()
        => Assert.True(BeagleTermPaths.Normalize(new string('x', 200)).Length <= 24);

    /// <summary>
    /// Both halves or neither. Isolating the database while sharing a daemon would leave one
    /// instance able to reach the other's PTY sessions through ids it happened to learn.
    /// </summary>
    [Fact]
    public void NamedInstance_AlsoGetsItsOwnSocketNamespace()
    {
        var previous = Environment.GetEnvironmentVariable(BeagleTermPaths.InstanceVariable);
        try
        {
            Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, null);
            var shared = SocketPathBuilder.Build("session-server");

            Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, "work");
            var isolated = SocketPathBuilder.Build("session-server");

            Assert.NotEqual(shared, isolated);
            Assert.Equal(shared, RunWithInstance(null, () => SocketPathBuilder.Build("session-server")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, previous);
        }
    }

    /// <summary>A socket path that exceeds the platform limit fails bind() with an opaque errno.</summary>
    [Fact]
    public void IsolatedSocketPath_StaysWithinThePlatformLimit()
    {
        var previous = Environment.GetEnvironmentVariable(BeagleTermPaths.InstanceVariable);
        try
        {
            Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, new string('x', 200));
            var path = SocketPathBuilder.Build("session-server");
            Assert.True(
                System.Text.Encoding.UTF8.GetByteCount(path) <= 108,
                $"socket path is {System.Text.Encoding.UTF8.GetByteCount(path)} bytes: {path}");
        }
        finally
        {
            Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, previous);
        }
    }

    private static T RunWithInstance<T>(string? instance, Func<T> action)
    {
        var previous = Environment.GetEnvironmentVariable(BeagleTermPaths.InstanceVariable);
        try
        {
            Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, instance);
            return action();
        }
        finally
        {
            Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, previous);
        }
    }
}
