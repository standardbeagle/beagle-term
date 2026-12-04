using System.Diagnostics;
using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The real registry behind <see cref="EnvironmentRefreshTests"/>' fake: read-only, so it changes
/// nothing on the machine it runs on. Prints what a read and a merge cost, which is the number the
/// "watch and cache" choice in <c>WindowsEnvironmentRefresh</c> rests on.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WindowsEnvironmentRefreshIntegrationTests(ITestOutputHelper output)
{
    [SkippableFact]
    public void ANewTerminal_HasEveryRegistryPathEntry_AndTheSessionsOwnVariables()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "reads the Windows registry");

        var source = new WindowsEnvironmentRefresh.WindowsRegistryEnvironmentSource();
        var snapshot = source.Read();
        Assert.NotNull(snapshot);
        Assert.Contains(RegistryEnvironmentMerge.PathName, snapshot!.Machine.Keys, StringComparer.OrdinalIgnoreCase);

        var refresh = new RegistryEnvironmentRefresh(source, Environment.GetEnvironmentVariable);
        var env = PtyEnvironment.Build(80, 24, overlay: null, refresh: refresh);

        var path = env.First(kv => string.Equals(kv.Key, "PATH", StringComparison.OrdinalIgnoreCase)).Value
            .Split(';', StringSplitOptions.RemoveEmptyEntries).Select(e => e.TrimEnd('\\'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var scope in new[] { snapshot.Machine, snapshot.User })
        {
            if (!scope.TryGetValue(RegistryEnvironmentMerge.PathName, out var value)) continue;
            var text = value.Expand ? Environment.ExpandEnvironmentVariables(value.Value) : value.Value;
            foreach (var entry in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                Assert.Contains(entry.TrimEnd('\\'), path);
        }
        foreach (var session in new[] { "USERPROFILE", "APPDATA", "SystemRoot" })
            Assert.Equal(Environment.GetEnvironmentVariable(session),
                env.FirstOrDefault(kv => string.Equals(kv.Key, session, StringComparison.OrdinalIgnoreCase)).Value);

        // The cost: a re-read (what a registry change pays, once, on the watch thread) and a merge (what
        // a spawn or a runspace read pays: cached per registry read and process PATH, so a fresh
        // instance is timed for the uncached figure).
        const int rounds = 200;
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < rounds; i++) source.Read();
        var read = sw.Elapsed.TotalMilliseconds / rounds;
        sw.Restart();
        for (var i = 0; i < rounds; i++)
            RegistryEnvironmentMerge.Changes(snapshot, snapshot, Environment.GetEnvironmentVariable);
        var merge = sw.Elapsed.TotalMilliseconds / rounds;
        sw.Restart();
        for (var i = 0; i < rounds; i++) refresh.Changes();
        var cached = sw.Elapsed.TotalMilliseconds / rounds;
        output.WriteLine($"registry read {read:F3} ms; merge {merge:F3} ms; cached Changes() {cached * 1000:F1} us " +
            $"({snapshot.Machine.Count} machine + {snapshot.User.Count} user values)");
    }
}
