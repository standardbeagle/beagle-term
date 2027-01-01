using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>What a thread's agent is started with (docs/design/chat-threads.md): its chat's setup, never its conversation.</summary>
public sealed class ChatThreadArgvTests
{
    private const string Id = "0f8fad5b-d9cb-469f-a165-70867728950e";

    private static string Line(string chat, string asked) =>
        string.Join(' ', ProcessRpcHandler.ThreadArgv(chat.Split(' '), asked.Split(' '), "NOTE"));

    [Fact]
    public void KeepsTheChatsFlags_AndDropsItsConversation() => Assert.Equal(
        "claude --print --add-dir /lib --append-system-prompt NOTE",
        Line($"claude --print --add-dir /lib --resume {Id}", "claude --print"));

    [Fact]
    public void TheLevelAndModelTheChatHasNow_ReplaceTheOnesItStartedWith()
    {
        Assert.Equal("claude --print --model sonnet --permission-mode plan --append-system-prompt NOTE",
            Line("claude --model opus --dangerously-skip-permissions --print", "claude --print --model sonnet --permission-mode plan"));
        Assert.Equal("claude --model sonnet --permission-mode default --append-system-prompt NOTE",
            Line("claude --model=opus --permission-mode=bypassPermissions", "claude --model sonnet --permission-mode default"));
        Assert.Equal("claude --effort low --append-system-prompt NOTE", Line("claude --effort high", "claude --effort low"));
        Assert.Equal("claude --effort high --append-system-prompt NOTE", Line("claude --effort high", "claude"));
        Assert.Equal("claude --append-system-prompt NOTE", Line("claude --effort high", "claude --effort default"));
        Assert.Equal("claude --append-system-prompt NOTE", Line("claude --effort=high", "claude --effort default"));
    }

    [Fact]
    public void WhatTheWindowDoesNotSay_StaysAsTheChatWasStarted() => Assert.Equal(
        "claude --model opus --permission-mode plan --append-system-prompt NOTE",
        Line("claude --model opus --permission-mode plan", "claude"));

    [Fact]
    public void TheUsersOwnPromptAddition_IsKeptBeforeTheNote()
    {
        var argv = ProcessRpcHandler.ThreadArgv(["claude", "--append-system-prompt", "Be brief."], ["claude"], "NOTE");
        Assert.Equal(["claude", "--append-system-prompt", "Be brief.\n\nNOTE"], argv);
    }
}
