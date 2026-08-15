using BeagleTerm.Acp;
using Xunit;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// Covers resolving an agent command against the user's shell PATH.
///
/// Motivating case, measured on this project's WSL host: opencode installed at
/// ~/.opencode/bin/opencode, exported from ~/.bashrc only. Login and non-interactive shells
/// cannot see it, and neither can the session-server daemon — so `/acp opencode` failed to
/// launch on a machine where the user runs opencode daily.
/// </summary>
public class AgentExecutableResolverTests : IDisposable
{
    public AgentExecutableResolverTests() => AgentExecutableResolver.ResetCacheForTest();
    public void Dispose() => AgentExecutableResolver.ResetCacheForTest();

    [Fact]
    public void Resolve_LeavesPathLikeCommandsUntouched()
    {
        // Already a path: the caller said exactly what to run, so never second-guess it.
        Assert.Equal("/usr/local/bin/opencode", AgentExecutableResolver.Resolve("/usr/local/bin/opencode"));
        Assert.Equal("./agent", AgentExecutableResolver.Resolve("./agent"));
        Assert.Equal(@"C:\tools\agent.exe", AgentExecutableResolver.Resolve(@"C:\tools\agent.exe"));
    }

    [Fact]
    public void Resolve_LeavesBlankCommandUntouched()
    {
        Assert.Equal("", AgentExecutableResolver.Resolve(""));
        Assert.Equal("   ", AgentExecutableResolver.Resolve("   "));
    }

    [Fact]
    public void Resolve_ReturnsCommandUnchangedWhenNowhereToBeFound()
    {
        // The caller's own "not found" error must still be what the user sees.
        AgentExecutableResolver.SetCacheForTest([]);
        const string missing = "beagle-no-such-agent-binary";
        Assert.Equal(missing, AgentExecutableResolver.Resolve(missing));
    }

    [SkippableFact]
    public void Resolve_FindsCommandOnlyPresentInTheShellPath()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "shell PATH resolution is Unix-only");

        // A directory the process PATH does not contain — exactly the ~/.opencode/bin case.
        var dir = Directory.CreateTempSubdirectory("beagle-acp-resolver").FullName;
        try
        {
            var name = "beagle-fake-agent";
            var full = Path.Combine(dir, name);
            File.WriteAllText(full, "#!/bin/sh\nexit 0\n");

            Assert.Equal(name, AgentExecutableResolver.Resolve(name));   // not yet visible

            AgentExecutableResolver.SetCacheForTest([dir]);              // now on the shell PATH
            Assert.Equal(full, AgentExecutableResolver.Resolve(name));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SplitPath_DropsEmptyEntries()
    {
        // An empty PATH element means "current directory" to POSIX. Searching cwd for an agent
        // binary would let a stray file in the working directory be executed.
        var entries = AgentExecutableResolver.SplitPath($"/a{Path.PathSeparator}{Path.PathSeparator}/b");
        Assert.Equal(["/a", "/b"], entries);
    }

    [Fact]
    public void SplitPath_HandlesNullAndEmpty()
    {
        Assert.Empty(AgentExecutableResolver.SplitPath(null));
        Assert.Empty(AgentExecutableResolver.SplitPath(""));
    }

    [Fact]
    public void FindOnPath_ReturnsFirstMatchInOrder()
    {
        var first = Directory.CreateTempSubdirectory("beagle-acp-first").FullName;
        var second = Directory.CreateTempSubdirectory("beagle-acp-second").FullName;
        try
        {
            File.WriteAllText(Path.Combine(first, "dupe"), "");
            File.WriteAllText(Path.Combine(second, "dupe"), "");

            Assert.Equal(
                Path.Combine(first, "dupe"),
                AgentExecutableResolver.FindOnPath("dupe", [first, second]));
        }
        finally
        {
            try { Directory.Delete(first, recursive: true); } catch { }
            try { Directory.Delete(second, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FindOnPath_SkipsMalformedEntriesInsteadOfThrowing()
    {
        var dir = Directory.CreateTempSubdirectory("beagle-acp-malformed").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "agent"), "");

            // A junk PATH entry must not take down the whole spawn.
            var found = AgentExecutableResolver.FindOnPath("agent", ["\0bad\0entry", dir]);
            Assert.Equal(Path.Combine(dir, "agent"), found);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FindOnPath_ReturnsNullWhenAbsent()
    {
        Assert.Null(AgentExecutableResolver.FindOnPath("nope", [Path.GetTempPath()]));
    }

    // --- Windows executable suffixes -----------------------------------------------------
    // A bare name is not a file name on Windows: `opencode` on disk is `opencode.exe`. The OS
    // loader applies PATHEXT when resolving a bare command; searching directories ourselves
    // means doing the same, or every Windows lookup silently misses.

    [SkippableFact]
    public void FindInDirectory_AppliesPathExtOnWindows()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "PATHEXT is Windows-only");

        var dir = Directory.CreateTempSubdirectory("beagle-acp-pathext").FullName;
        try
        {
            var exe = Path.Combine(dir, "beagle-fake-agent.exe");
            File.WriteAllText(exe, "");

            // Case-insensitive: the suffix comes from PATHEXT, which is conventionally
            // uppercase, and Windows paths do not distinguish case anyway.
            Assert.Equal(exe, AgentExecutableResolver.FindInDirectory("beagle-fake-agent", dir),
                ignoreCase: true);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [SkippableFact]
    public void FindInDirectory_PrefersExactNameOverSuffixedMatch()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "PATHEXT is Windows-only");

        var dir = Directory.CreateTempSubdirectory("beagle-acp-exact").FullName;
        try
        {
            var exact = Path.Combine(dir, "agent");
            File.WriteAllText(exact, "");
            File.WriteAllText(Path.Combine(dir, "agent.exe"), "");

            // An exact filename match wins: the caller named a real file.
            Assert.Equal(exact, AgentExecutableResolver.FindInDirectory("agent", dir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ExecutableSuffixes_AlwaysOffersTheEmptySuffixFirst()
    {
        Assert.Equal(string.Empty, AgentExecutableResolver.ExecutableSuffixes().First());
    }

    [SkippableFact]
    public void ExecutableSuffixes_IncludesExeOnWindows()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "PATHEXT is Windows-only");
        Assert.Contains(
            AgentExecutableResolver.ExecutableSuffixes(),
            s => s.Equals(".EXE", StringComparison.OrdinalIgnoreCase));
    }

    [SkippableFact]
    public void ExecutableSuffixes_YieldsOnlyTheEmptySuffixOnUnix()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix-only expectation");
        Assert.Equal([string.Empty], AgentExecutableResolver.ExecutableSuffixes().ToArray());
    }

    [SkippableFact]
    public void Resolve_FindsAgentPresentOnlyInTheUserPathOnWindows()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "User/Machine PATH scopes are Windows-only");

        // Reproduces the real case: installed after the process started, so the directory is
        // in the User PATH (registry) but not in the inherited process PATH.
        var dir = Directory.CreateTempSubdirectory("beagle-acp-userpath").FullName;
        var priorUserPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
        try
        {
            var exe = Path.Combine(dir, "beagle-fake-user-agent.exe");
            File.WriteAllText(exe, "");

            Assert.Equal("beagle-fake-user-agent",
                AgentExecutableResolver.Resolve("beagle-fake-user-agent"));

            Environment.SetEnvironmentVariable(
                "PATH", $"{priorUserPath};{dir}", EnvironmentVariableTarget.User);

            Assert.Equal(exe, AgentExecutableResolver.Resolve("beagle-fake-user-agent"),
                ignoreCase: true);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", priorUserPath, EnvironmentVariableTarget.User);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
