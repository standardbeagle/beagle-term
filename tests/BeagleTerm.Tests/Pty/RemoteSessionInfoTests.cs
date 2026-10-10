using System.Text.Json;
using BeagleTerm.Pty;
using Xunit;

namespace BeagleTerm.Tests.Pty;

public class RemoteSessionInfoTests
{
    [Fact]
    public void FromJson_ParsesTypeField()
    {
        var json = JsonDocument.Parse("""
            { "sessionId": "abc123", "type": "pty", "name": "bash-1", "running": true }
        """).RootElement;

        var info = RemoteSessionInfo.FromJson(json);

        Assert.Equal("abc123", info.Id);
        Assert.Equal("pty", info.Type);
        Assert.Equal("bash-1", info.Name);
        Assert.True(info.Running);
    }

    [Fact]
    public void FromJson_DefaultsTypeToPty_WhenMissing()
    {
        var json = JsonDocument.Parse("""
            { "sessionId": "abc123", "name": "bash-1" }
        """).RootElement;

        var info = RemoteSessionInfo.FromJson(json);

        Assert.Equal("pty", info.Type);
    }

    [Fact]
    public void FromJson_ParsesPsType()
    {
        var json = JsonDocument.Parse("""
            { "sessionId": "ps1", "type": "ps", "name": "PowerShell", "cwd": "/home/user" }
        """).RootElement;

        var info = RemoteSessionInfo.FromJson(json);

        Assert.Equal("ps", info.Type);
        Assert.Equal("PowerShell", info.Name);
    }

    /// <summary>
    /// A PowerShell manager is listed only while it is live, and a daemon older than the field
    /// sends no <c>running</c> for it. Absent used to read as false, so the reconcile after an SSH
    /// reconnect reported every surviving PowerShell session as exited.
    /// </summary>
    [Fact]
    public void FromJson_PsEntryWithoutRunning_IsRunning()
    {
        var json = JsonDocument.Parse("""
            { "sessionId": "ps1", "type": "ps", "name": "PowerShell", "cwd": "/home/user" }
        """).RootElement;

        Assert.True(RemoteSessionInfo.FromJson(json).Running);
    }

    /// <summary>What the daemon says wins: tolerance covers only the missing field.</summary>
    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void FromJson_PsEntryWithRunning_ReportsWhatTheDaemonSaid(string running, bool expected)
    {
        var json = JsonDocument.Parse(
            $$"""{ "sessionId": "ps1", "type": "ps", "running": {{running}} }""").RootElement;

        Assert.Equal(expected, RemoteSessionInfo.FromJson(json).Running);
    }

    /// <summary>A PTY always reports the field; one that does not is still not assumed alive.</summary>
    [Fact]
    public void FromJson_PtyEntryWithoutRunning_IsNotRunning()
    {
        var json = JsonDocument.Parse("""
            { "sessionId": "abc123", "type": "pty", "name": "bash-1" }
        """).RootElement;

        Assert.False(RemoteSessionInfo.FromJson(json).Running);
    }

    [Fact]
    public void FromJson_ParsesExitCode()
    {
        var json = JsonDocument.Parse("""
            { "sessionId": "abc123", "type": "pty", "running": false, "exitCode": 42 }
        """).RootElement;

        var info = RemoteSessionInfo.FromJson(json);

        Assert.False(info.Running);
        Assert.Equal(42, info.ExitCode);
    }

    [Fact]
    public void FromJson_ExitCodeNull_WhenRunning()
    {
        var json = JsonDocument.Parse("""
            { "sessionId": "abc123", "type": "pty", "running": true }
        """).RootElement;

        var info = RemoteSessionInfo.FromJson(json);

        Assert.True(info.Running);
        Assert.Null(info.ExitCode);
    }

    [Fact]
    public void FromJson_ExitCodeNull_WhenNotPresent()
    {
        var json = JsonDocument.Parse("""
            { "sessionId": "abc123", "running": false }
        """).RootElement;

        var info = RemoteSessionInfo.FromJson(json);

        Assert.Null(info.ExitCode);
    }

    [Fact]
    public void FromJson_ParsesAllFields()
    {
        var json = JsonDocument.Parse("""
            {
                "sessionId": "sess1",
                "type": "pty",
                "name": "vim-1",
                "command": "/usr/bin/vim",
                "cwd": "/home/user",
                "pid": 12345,
                "running": true,
                "attached": true,
                "exitCode": null
            }
        """).RootElement;

        var info = RemoteSessionInfo.FromJson(json);

        Assert.Equal("sess1", info.Id);
        Assert.Equal("pty", info.Type);
        Assert.Equal("vim-1", info.Name);
        Assert.Equal("/usr/bin/vim", info.Command);
        Assert.Equal("/home/user", info.Cwd);
        Assert.Equal(12345, info.Pid);
        Assert.True(info.Running);
        Assert.True(info.Attached);
        Assert.Null(info.ExitCode);
    }
}
