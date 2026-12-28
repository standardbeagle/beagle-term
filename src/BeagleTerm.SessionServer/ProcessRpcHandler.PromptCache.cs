using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.PromptCache;

namespace BeagleTerm.SessionServer;

/// <summary>What the prompt-cache board (<see cref="PromptCacheBoard"/>) asks of the processes, and what their listings say of it.</summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>Where an agent's prompt cache stands, once wired.</summary>
    internal Func<string, PromptCacheBoard.Entry?>? PromptCacheOf { get; set; }

    /// <summary>The live Claude chats and terminals whose conversation is known.</summary>
    internal IEnumerable<PromptCacheBoard.Agent> PromptCacheAgents()
    {
        var now = ActivityClock.GetUtcNow().UtcDateTime;
        foreach (var process in LiveProcesses())
        {
            if (process.IsReadOnly || ConversationOf(process) is not { } sessionId) continue;
            var working = process.Turns is { } turns
                ? turns.Snapshot().Running && !_claudeQueue.HasPendingQuestion(process.Id)
                : process.CurrentActivity(now)?.State == ActivityClassifier.Working;
            yield return new(process.Id, working, Conversation: (sessionId, process.CurrentResumeOwner?.Pid ?? process.Model.Pid ?? 0));
        }
    }

    /// <summary>The conversations folder of the Claude Code running as <paramref name="pid"/>: an account of its own has its own.</summary>
    internal string ClaudeProjectsRootOf(int pid)
    {
        var environment = ClaudeTerminalToChat.EnvironmentOf(pid);
        return environment.ContainsKey("CLAUDE_CONFIG_DIR")
            ? ClaudeSessionDirectory.ProjectsRootIn(ClaudeTerminalToChat.ConfigDirOf(environment, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
            : ClaudeProjectsRoot();
    }
}
