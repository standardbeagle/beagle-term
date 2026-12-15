using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// The daemon's record of <c>/claude</c> chats continuing in a terminal (design §4.5, D8), and the two command lines a
/// handover builds. Pure logic: no process, no daemon.
/// </summary>
public sealed class ClaudeTerminalHandoverTests
{
    private const string Session = "0f8fad5b-d9cb-469f-a165-70867728950e";

    private static readonly string[] ChatArgv =
    [
        "/usr/local/bin/claude", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
        "--permission-prompt-tool", "stdio", "--model", "opus", "--dangerously-skip-permissions",
    ];

    private static ClaudeHandoverRecord Record(string chat = "chat-1", string session = Session) => new()
    {
        ChatId = chat, SessionId = session, SessionManagerId = "sm-1", Cwd = "/work", ChatArgv = ChatArgv,
    };

    [Fact]
    public void TheTerminal_ResumesTheConversation_WithTheUsersFlags_AndWithoutTheProtocol()
    {
        var argv = ClaudeHandoverArgv.ForTerminal(ChatArgv, Session);
        Assert.NotNull(argv);
        Assert.Equal("/usr/local/bin/claude", argv![0]);
        Assert.DoesNotContain("--input-format", argv);
        Assert.DoesNotContain("--output-format", argv);
        Assert.DoesNotContain("stream-json", argv);
        Assert.DoesNotContain("--verbose", argv);
        Assert.DoesNotContain("--permission-prompt-tool", argv);
        Assert.DoesNotContain("-p", argv);
        Assert.Contains("--model", argv);
        Assert.Contains("--dangerously-skip-permissions", argv);
        var resume = argv.ToList().IndexOf("--resume");
        Assert.True(resume > 0);
        Assert.Equal(Session, argv[resume + 1]);
    }

    [Fact]
    public void BackToChat_IsTheChatsOwnArgv_WithTheResume()
    {
        var argv = ClaudeHandoverArgv.ForChat(ChatArgv, Session);
        Assert.NotNull(argv);
        Assert.Contains("--input-format", argv!);
        Assert.Contains("stream-json", argv);
        Assert.Equal(Session, argv[argv.ToList().IndexOf("--resume") + 1]);
    }

    [Fact]
    public void NotAConversationId_OrNotClaude_BuildsNothing()
    {
        Assert.Null(ClaudeHandoverArgv.ForTerminal(ChatArgv, "not-a-uuid"));
        Assert.Null(ClaudeHandoverArgv.ForTerminal(["bash", "-c", "x"], Session));
        Assert.Null(ClaudeHandoverArgv.ForChat(["bash"], Session));
    }

    [Fact]
    public void OneHandoverPerChat_AndPerConversation()
    {
        var handovers = new ClaudeTerminalHandovers();
        Assert.True(handovers.TryBegin(Record()));
        Assert.False(handovers.TryBegin(Record()), "the same chat twice");
        Assert.False(handovers.TryBegin(Record(chat: "chat-2")), "another chat on the same conversation");
        Assert.True(handovers.TryBegin(Record(chat: "chat-3", session: Guid.NewGuid().ToString())));
        Assert.True(handovers.IsConversationBusy(Session));
        Assert.False(handovers.IsConversationBusy(Session, exceptChat: "chat-1"));
        Assert.False(handovers.IsConversationBusy(null));
    }

    [Fact]
    public void BackToChat_IsAllowedOnlyOnceTheTerminalHasExited()
    {
        var handovers = new ClaudeTerminalHandovers();
        handovers.TryBegin(Record());
        Assert.False((bool)handovers.WireOf("chat-1")!["canReturn"]!);
        Assert.Equal("stopping", handovers.WireOf("chat-1")!["state"]);

        Assert.True(handovers.TryMove("chat-1", ClaudeHandoverPhase.Stopping, ClaudeHandoverPhase.InTerminal, r => r.TerminalProcessId = "term-1"));
        var inTerminal = handovers.WireOf("chat-1")!;
        Assert.Equal("terminal", inTerminal["state"]);
        Assert.False((bool)inTerminal["canReturn"]!);
        Assert.NotNull(inTerminal["returnBlocked"]);
        Assert.False(handovers.TryMove("chat-1", ClaudeHandoverPhase.TerminalExited, ClaudeHandoverPhase.Returning), "the terminal still runs");

        Assert.Null(handovers.OnTerminalExited("someone-else"));
        Assert.Equal("chat-1", handovers.OnTerminalExited("term-1"));
        Assert.Null(handovers.OnTerminalExited("term-1"));
        var exited = handovers.WireOf("chat-1")!;
        Assert.Equal("terminal-exited", exited["state"]);
        Assert.True((bool)exited["canReturn"]!);
        Assert.Null(exited["returnBlocked"]);

        Assert.True(handovers.TryMove("chat-1", ClaudeHandoverPhase.TerminalExited, ClaudeHandoverPhase.Returning));
        Assert.False(handovers.TryMove("chat-1", ClaudeHandoverPhase.TerminalExited, ClaudeHandoverPhase.Returning), "Back to chat once");
        Assert.True(handovers.Holds("chat-1"));
        handovers.Remove("chat-1");
        Assert.False(handovers.Holds("chat-1"));
        Assert.Null(handovers.WireOf("chat-1"));
        Assert.False(handovers.IsConversationBusy(Session));
    }
}
