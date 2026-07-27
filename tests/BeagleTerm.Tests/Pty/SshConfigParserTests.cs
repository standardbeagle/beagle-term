using Xunit;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.Tests.Pty;

public class SshConfigReaderTests
{
    private static string WriteTempConfig(string content)
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, content);
        return path;
    }

    #region ParseBlocks

    [Fact]
    public void ParseBlocks_Empty_ReturnsEmpty()
    {
        var blocks = SshConfigReader.ParseBlocks([]);
        Assert.Empty(blocks);
    }

    [Fact]
    public void ParseBlocks_SingleBlock_ParsesDirectives()
    {
        var lines = new[]
        {
            "Host devbox",
            "  HostName 10.0.0.5",
            "  User alice",
            "  Port 2222"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        Assert.Single(blocks);
        Assert.True(blocks[0].TryGetFirst("HostName", out var hn));
        Assert.Equal("10.0.0.5", hn);
        Assert.True(blocks[0].TryGetFirst("User", out var u));
        Assert.Equal("alice", u);
        Assert.True(blocks[0].TryGetFirst("Port", out var p));
        Assert.Equal("2222", p);
    }

    [Fact]
    public void ParseBlocks_MultipleBlocks()
    {
        var lines = new[]
        {
            "Host alpha",
            "  HostName alpha.example.com",
            "Host beta",
            "  HostName beta.example.com",
            "  Port 3333"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        Assert.Equal(2, blocks.Length);
    }

    [Fact]
    public void ParseBlocks_CommentsAndBlankLines_Ignored()
    {
        var lines = new[]
        {
            "# This is a comment",
            "",
            "Host devbox",
            "  # inline comment",
            "  HostName 10.0.0.5",
            ""
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        Assert.Single(blocks);
        Assert.True(blocks[0].TryGetFirst("HostName", out var hn));
        Assert.Equal("10.0.0.5", hn);
    }

    [Fact]
    public void ParseBlocks_EqualsDelimiter()
    {
        var lines = new[]
        {
            "Host devbox",
            "  HostName=10.0.0.5",
            "  User=alice"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        Assert.Single(blocks);
        Assert.True(blocks[0].TryGetFirst("HostName", out var hn));
        Assert.Equal("10.0.0.5", hn);
    }

    [Fact]
    public void ParseBlocks_MultipleIdentityFiles_Accumulate()
    {
        var lines = new[]
        {
            "Host devbox",
            "  IdentityFile ~/.ssh/id_ed25519",
            "  IdentityFile ~/.ssh/id_rsa"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        Assert.Single(blocks);
        Assert.True(blocks[0].TryGetAll("IdentityFile", out var files));
        Assert.Equal(2, files.Count);
    }

    [Fact]
    public void ParseBlocks_GlobalDefaults_BeforeFirstHost()
    {
        var lines = new[]
        {
            "User defaultuser",
            "Port 2200",
            "Host devbox",
            "  HostName 10.0.0.5"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        Assert.Equal(2, blocks.Length);
        // First block should be the implicit Host * block
        Assert.Contains("*", blocks[0].Patterns);
        Assert.True(blocks[0].TryGetFirst("User", out var u));
        Assert.Equal("defaultuser", u);
    }

    [Fact]
    public void ParseBlocks_MultiPatternHostLine()
    {
        var lines = new[]
        {
            "Host alpha beta gamma",
            "  User shared"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        Assert.Single(blocks);
        Assert.Equal(new[] { "alpha", "beta", "gamma" }, blocks[0].Patterns);
    }

    [Fact]
    public void ParseBlocks_MatchBlock_Skipped()
    {
        var lines = new[]
        {
            "Host devbox",
            "  HostName 10.0.0.5",
            "Match host *.example.com",
            "  User matchuser",
            "Host prod",
            "  HostName prod.example.com"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        // devbox, match (empty patterns), prod
        Assert.Equal(3, blocks.Length);
        // The match block should have empty patterns
        Assert.Empty(blocks[1].Patterns);
    }

    #endregion

    #region MatchPattern

    [Fact]
    public void MatchPattern_Exact_Matches()
    {
        Assert.True(SshConfigReader.MatchPattern("devbox", "devbox"));
    }

    [Fact]
    public void MatchPattern_Exact_NoMatch()
    {
        Assert.False(SshConfigReader.MatchPattern("devbox", "prodbox"));
    }

    [Fact]
    public void MatchPattern_WildcardStar_MatchesAny()
    {
        Assert.True(SshConfigReader.MatchPattern("*", "anything"));
    }

    [Fact]
    public void MatchPattern_WildcardStar_Empty()
    {
        Assert.True(SshConfigReader.MatchPattern("*", ""));
    }

    [Fact]
    public void MatchPattern_WildcardQuestion_MatchesSingleChar()
    {
        Assert.True(SshConfigReader.MatchPattern("dev?ox", "devbox"));
        Assert.False(SshConfigReader.MatchPattern("dev?ox", "devbbox"));
    }

    [Fact]
    public void MatchPattern_DomainSuffix()
    {
        Assert.True(SshConfigReader.MatchPattern("*.example.com", "server.example.com"));
        Assert.False(SshConfigReader.MatchPattern("*.example.com", "example.com"));
    }

    [Fact]
    public void MatchPattern_Prefix()
    {
        Assert.True(SshConfigReader.MatchPattern("dev*", "devbox"));
        Assert.True(SshConfigReader.MatchPattern("dev*", "dev"));
        Assert.False(SshConfigReader.MatchPattern("dev*", "prodbox"));
    }

    #endregion

    #region ApplyMatchingBlocks

    [Fact]
    public void ApplyMatchingBlocks_FirstMatchWins_ForScalarDirectives()
    {
        var lines = new[]
        {
            "Host devbox",
            "  User alice",
            "  Port 2222",
            "Host dev*",
            "  User bob",
            "  Port 3333",
            "  HostName fallback.example.com"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        var result = SshConfigReader.ApplyMatchingBlocks("devbox", blocks);

        Assert.NotNull(result);
        Assert.Equal("alice", result!.User);     // first match wins
        Assert.Equal(2222, result.Port);          // first match wins
        Assert.Equal("fallback.example.com", result.HostName); // filled from second block
    }

    [Fact]
    public void ApplyMatchingBlocks_HostStarDefaults()
    {
        var lines = new[]
        {
            "Host devbox",
            "  HostName 10.0.0.5",
            "Host *",
            "  User defaultuser",
            "  Port 2200"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        var result = SshConfigReader.ApplyMatchingBlocks("devbox", blocks);

        Assert.NotNull(result);
        Assert.Equal("10.0.0.5", result!.HostName);
        Assert.Equal("defaultuser", result.User); // from Host *
        Assert.Equal(2200, result.Port);           // from Host *
    }

    [Fact]
    public void ApplyMatchingBlocks_IdentityFileAccumulates()
    {
        var lines = new[]
        {
            "Host devbox",
            "  IdentityFile ~/.ssh/id_devbox",
            "Host *",
            "  IdentityFile ~/.ssh/id_default"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        var result = SshConfigReader.ApplyMatchingBlocks("devbox", blocks);

        Assert.NotNull(result);
        Assert.NotNull(result!.IdentityFiles);
        Assert.Equal(2, result.IdentityFiles!.Count);
    }

    [Fact]
    public void ApplyMatchingBlocks_NoMatch_ReturnsNull()
    {
        var lines = new[]
        {
            "Host devbox",
            "  HostName 10.0.0.5"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        var result = SshConfigReader.ApplyMatchingBlocks("prodbox", blocks);

        Assert.Null(result);
    }

    [Fact]
    public void ApplyMatchingBlocks_PortAsInt()
    {
        var lines = new[]
        {
            "Host devbox",
            "  Port 8022"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);
        var result = SshConfigReader.ApplyMatchingBlocks("devbox", blocks);

        Assert.NotNull(result);
        Assert.Equal(8022, result!.Port);
    }

    [Fact]
    public void ApplyMatchingBlocks_NegationExcludesBlock()
    {
        var lines = new[]
        {
            "Host * !prodbox",
            "  User devuser",
            "Host *",
            "  User fallback"
        };
        var blocks = SshConfigReader.ParseBlocks(lines);

        var devResult = SshConfigReader.ApplyMatchingBlocks("devbox", blocks);
        Assert.NotNull(devResult);
        Assert.Equal("devuser", devResult!.User);

        var prodResult = SshConfigReader.ApplyMatchingBlocks("prodbox", blocks);
        Assert.NotNull(prodResult);
        Assert.Equal("fallback", prodResult!.User); // first block excluded by negation
    }

    #endregion

    #region ExpandTilde

    [Fact]
    public void ExpandTilde_TildeSlashPath_Expands()
    {
        var result = SshConfigReader.ExpandTilde("~/path/to/key");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(home, "path/to/key"), result);
    }

    [Fact]
    public void ExpandTilde_AbsolutePath_Unchanged()
    {
        var result = SshConfigReader.ExpandTilde("/etc/ssh/key");
        Assert.Equal("/etc/ssh/key", result);
    }

    [Fact]
    public void ExpandTilde_BareTilde_ReturnsHome()
    {
        var result = SshConfigReader.ExpandTilde("~");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(home, result);
    }

    #endregion

    #region Resolve (integration with temp files)

    [Fact]
    public void Resolve_WithTempConfigFile_ResolvesAlias()
    {
        var config = WriteTempConfig("""
            Host devbox
              HostName 10.0.0.5
              User alice
              Port 2222
            """);
        try
        {
            var result = SshConfigReader.Resolve("devbox", config);
            Assert.NotNull(result);
            Assert.Equal("10.0.0.5", result!.HostName);
            Assert.Equal("alice", result.User);
            Assert.Equal(2222, result.Port);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void Resolve_MissingConfigFile_ReturnsNull()
    {
        var result = SshConfigReader.Resolve("devbox", "/tmp/nonexistent-ssh-config-" + Guid.NewGuid());
        Assert.Null(result);
    }

    [Fact]
    public void Resolve_AliasNotFound_ReturnsNull()
    {
        var config = WriteTempConfig("""
            Host devbox
              HostName 10.0.0.5
            """);
        try
        {
            var result = SshConfigReader.Resolve("prodbox", config);
            Assert.Null(result);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void Resolve_HostStarMatchesUnknownAlias()
    {
        var config = WriteTempConfig("""
            Host *
              User defaultuser
            """);
        try
        {
            var result = SshConfigReader.Resolve("anyhost", config);
            Assert.NotNull(result);
            Assert.Equal("defaultuser", result!.User);
        }
        finally
        {
            File.Delete(config);
        }
    }

    #endregion
}
