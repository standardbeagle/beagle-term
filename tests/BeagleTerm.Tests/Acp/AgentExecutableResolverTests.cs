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
}
