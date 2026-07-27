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
