using System.Text;
using BeagleTerm.Acp;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>/claude</c> on WSL failed with <c>process.spawn: Win32Exception: An error occurred trying to
/// start process 'claude' ... No such file or directory</c>: the CLI lives at
/// <c>~/.local/bin/claude</c>, which the user's interactive shell has on PATH (from ~/.bashrc) and
/// the non-interactively started daemon does not — and Process.Start searches the DAEMON's PATH.
/// The /acp path already resolved bare names through <see cref="AgentExecutableResolver"/>; no
/// session-server spawn did. These pin the resolution (stub executables in a temp dir that no PATH
/// the test process has contains), and the actionable error when a name is found nowhere.
/// </summary>
[Collection("ProcessEnvironment")] // shares AgentExecutableResolver's static shell-PATH cache
public sealed class SpawnCommandResolverTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("beagle-spawn-resolve").FullName;

    public SpawnCommandResolverTests() => AgentExecutableResolver.ResetCacheForTest();

    public void Dispose()
    {
        AgentExecutableResolver.ResetCacheForTest();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>A runnable stub that prints a marker: <c>name.cmd</c> on Windows, an executable sh script elsewhere.</summary>
    private string WriteStub(string name, string marker)
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(_dir, name + ".cmd");
            File.WriteAllText(cmd, $"@echo {marker}\r\n");
            return cmd;
        }

        var script = Path.Combine(_dir, name);
        File.WriteAllText(script, $"#!/bin/sh\necho {marker}\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    [Fact]
    public async Task BareName_OnTheChildsPathOnly_IsResolved_AndStarts()
    {
        var stub = WriteStub("beagle-stub-cli", "stub-ran");
        AgentExecutableResolver.SetCacheForTest([]); // no shell probe: the child's PATH must be enough

        var env = new Dictionary<string, string> { ["PATH"] = _dir };
        var resolved = SpawnCommandResolver.Resolve("beagle-stub-cli", env);
        Assert.Equal(stub, resolved, ignoreCase: true);

        // And the pipes spawn /claude uses actually starts it from the resolved path.
        using var connection = PipeProcessConnection.Spawn(resolved, null, _dir, env);
        var output = await ReadAllAsync(connection.ReaderStream);
        Assert.Contains("stub-ran", output);
    }

    /// <summary>
    /// The child environment is built over the process's own, so on Windows its search path is
    /// keyed <c>Path</c>, the way the OS spells it. An exact <c>"PATH"</c> lookup missed it and a
    /// session's <c>$env:PATH</c> edit never reached a spawn.
    /// </summary>
    [SkippableFact]
    public void BareName_OnAChildPathKeyedInWindowsCasing_IsResolved()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "environment names are case-sensitive off Windows");
        var stub = WriteStub("beagle-stub-cased", "x");
        AgentExecutableResolver.SetCacheForTest([]);

        var env = new Dictionary<string, string> { ["Path"] = _dir };
        Assert.Equal(stub, SpawnCommandResolver.Resolve("beagle-stub-cased", env), ignoreCase: true);
    }

    [SkippableFact]
    public void BareName_OnlyTheUsersInteractiveShellKnows_IsResolved()
    {
        Skip.If(OperatingSystem.IsWindows(),
            "Windows supplements from the User/Machine PATH (AgentExecutableResolverTests covers it)");

        // Exactly ~/.local/bin/claude: on the interactive shell's PATH, not the daemon's.
        var stub = WriteStub("beagle-stub-claude", "x");
        Assert.Equal("beagle-stub-claude", SpawnCommandResolver.Resolve("beagle-stub-claude", null));

        AgentExecutableResolver.ResetCacheForTest();
        AgentExecutableResolver.SetCacheForTest([_dir]); // what `bash -ic` reports
        Assert.Equal(stub, SpawnCommandResolver.Resolve("beagle-stub-claude", new Dictionary<string, string>()));
    }

    [Fact]
    public void PathsAndUnknownNames_ArePassedThrough()
    {
        AgentExecutableResolver.SetCacheForTest([]);
        var absolute = Path.Combine(_dir, "not-there");
        Assert.Equal(absolute, SpawnCommandResolver.Resolve(absolute, null));
        Assert.Equal("./relative", SpawnCommandResolver.Resolve("./relative", null));
        // Never refused up front: the OS loader may find what this search cannot.
        Assert.Equal("beagle-no-such-cli-zz", SpawnCommandResolver.Resolve("beagle-no-such-cli-zz", null));
    }

    [Fact]
    public void FailedStart_OfABareName_BecomesAnActionableNotFound()
    {
        var name = "beagle-no-such-cli-" + Guid.NewGuid().ToString("N")[..8];
        var ex = Assert.ThrowsAny<Exception>(() => PipeProcessConnection.Spawn(name, null, _dir, null));

        var translated = Assert.IsType<ExecutableNotFoundException>(SpawnCommandResolver.TranslateStartFailure(ex, name));
        Assert.Equal(name, translated.Command);
        Assert.StartsWith($"'{name}' was not found on the host's PATH", translated.Message);
        Assert.DoesNotContain(_dir, translated.Message); // fixed text + the client's own name, nothing host-derived

        // A path that failed is not a PATH problem: left as the fault it is.
        var absolute = Path.Combine(_dir, name);
        var pathEx = Assert.ThrowsAny<Exception>(() => PipeProcessConnection.Spawn(absolute, null, _dir, null));
        Assert.Same(pathEx, SpawnCommandResolver.TranslateStartFailure(pathEx, absolute));
    }

    /// <summary>
    /// A PTY fork succeeds before its exec fails, so on Unix an unknown program used to end the
    /// terminal blank with exit 2 — a Restart of the bash alias <c>cdsp</c> did exactly that. A bare
    /// name still bare after <see cref="SpawnCommandResolver.Resolve"/> is refused up front there.
    /// </summary>
    [Fact]
    public void PtySpawn_OfAnUnresolvedBareName_IsRefusedOnUnixOnly()
    {
        var name = "beagle-no-such-cli-" + Guid.NewGuid().ToString("N")[..8];
        if (OperatingSystem.IsWindows())
        {
            // The loader finds things the search cannot (app execution aliases); ConPTY reports a
            // failed start itself.
            SpawnCommandResolver.ThrowIfUnresolvedForPty(name);
        }
        else
        {
            var refused = Assert.Throws<ExecutableNotFoundException>(() => SpawnCommandResolver.ThrowIfUnresolvedForPty(name));
            Assert.Equal(name, refused.Command);
            Assert.Contains("alias", refused.Message);
        }

        // A resolved path is the exec's to judge, on every platform.
        SpawnCommandResolver.ThrowIfUnresolvedForPty(Path.Combine(_dir, name));
    }

    private static async Task<string> ReadAllAsync(Stream stream)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sb = new StringBuilder();
        var buffer = new byte[256];
        int n;
        while ((n = await stream.ReadAsync(buffer, cts.Token)) > 0)
            sb.Append(Encoding.UTF8.GetString(buffer, 0, n));
        return sb.ToString();
    }
}
