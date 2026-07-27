using Xunit;
using BeagleTerm.Terminal;

namespace BeagleTerm.Tests.Terminal;

public class TerminalSocketAuthTests
{
    [Fact]
    public void GenerateKey_ReturnsNonEmptyString()
    {
        var key = TerminalSocketAuth.GenerateKey();
        Assert.False(string.IsNullOrEmpty(key));
    }

    [Fact]
    public void GenerateKey_ReturnsBase64UrlEncoded()
    {
        var key = TerminalSocketAuth.GenerateKey();
        // Base64url uses only alphanumeric, hyphen, underscore
        Assert.Matches(@"^[A-Za-z0-9_-]+$", key);
    }

    [Fact]
    public void GenerateKey_Returns43CharString()
    {
        // 32 bytes -> 44 base64 chars -> 43 without trailing '='
        var key = TerminalSocketAuth.GenerateKey();
        Assert.Equal(43, key.Length);
    }

    [Fact]
    public void GenerateKey_ProducesUniqueKeys()
    {
        var key1 = TerminalSocketAuth.GenerateKey();
        var key2 = TerminalSocketAuth.GenerateKey();
        Assert.NotEqual(key1, key2);
    }

    [Fact]
    public void ValidateKey_CorrectKey_ReturnsTrue()
    {
        var key = TerminalSocketAuth.GenerateKey();
        Assert.True(TerminalSocketAuth.ValidateKey(key, key));
    }

    [Fact]
    public void ValidateKey_IncorrectKey_ReturnsFalse()
    {
        var key = TerminalSocketAuth.GenerateKey();
        var wrong = TerminalSocketAuth.GenerateKey();
        Assert.False(TerminalSocketAuth.ValidateKey(key, wrong));
    }

    [Fact]
    public void ValidateKey_EmptyExpected_ReturnsFalse()
    {
        var key = TerminalSocketAuth.GenerateKey();
        Assert.False(TerminalSocketAuth.ValidateKey("", key));
    }

    [Fact]
    public void ValidateKey_EmptyProvided_ReturnsFalse()
    {
        var key = TerminalSocketAuth.GenerateKey();
        Assert.False(TerminalSocketAuth.ValidateKey(key, ""));
    }

    [Fact]
    public void ValidateKey_NullExpected_ReturnsFalse()
    {
        var key = TerminalSocketAuth.GenerateKey();
        Assert.False(TerminalSocketAuth.ValidateKey(null!, key));
    }

    [Fact]
    public void ValidateKey_NullProvided_ReturnsFalse()
    {
        var key = TerminalSocketAuth.GenerateKey();
        Assert.False(TerminalSocketAuth.ValidateKey(key, null!));
    }

    [Fact]
    public void ValidateKey_DifferentLengths_ReturnsFalse()
    {
        var key = TerminalSocketAuth.GenerateKey();
        Assert.False(TerminalSocketAuth.ValidateKey(key, key + "x"));
    }
}
