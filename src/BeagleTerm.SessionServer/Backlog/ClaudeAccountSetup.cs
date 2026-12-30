using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Gets a Claude account folder ready for an agent nobody sits in front of (docs/design/backlog/DESIGN.md §5.5). A folder that is
/// only signed in still has Claude's first-run page and its trust question ahead, and an agent stands at them until somebody looks.
///
/// <para>
/// It repeats answers and gives none: what the user said yes to in their normal Claude (<c>hasCompletedOnboarding</c>, and the
/// project's <c>hasTrustDialogAccepted</c>) is said in the account's <c>.claude.json</c> too. Where they have not, the agent does not start. Nothing
/// else in that file is changed, and no other file of the folder is opened: the one with its credentials is not this server's to read.
/// </para>
/// </summary>
internal static class ClaudeAccountSetup
{
    private const string Onboarded = "hasCompletedOnboarding";
    private const UnixFileMode OwnersAlone = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <param name="Reason">In the user's words.</param>
    /// <param name="Final">Only the user can put it right: another try would come to the same.</param>
    internal sealed record Problem(string Reason, bool Final);

    /// <summary>Null once claude would start at its prompt in <paramref name="folder"/>; else why it would not.</summary>
    /// <param name="own">BeagleTerm made this folder, from a project the user works on: it is trusted as it is (<see cref="ClaudeWorktreeTrust"/>).</param>
    public static async Task<Problem?> PrepareAsync(string accountConfig, string normalConfig, string folder, bool own, CancellationToken ct, TimeSpan? waitAtMost = null)
    {
        var account = Path.GetDirectoryName(accountConfig)!;
        if (!Directory.Exists(account)) return new("The Claude account's folder is not there: " + account, Final: true);
        // The usual case, without the lock its running sessions share.
        if (IsReady(accountConfig, folder)) return null;

        bool onboarded, trusted;
        try
        {
            var normal = File.Exists(normalConfig) ? ClaudeWorktreeTrust.Read(normalConfig) : null;
            (onboarded, trusted) = (ClaudeWorktreeTrust.IsYes(normal?[Onboarded]), own || IsTrusted(normal, folder));
        }
        catch (Exception ex) when (ClaudeWorktreeTrust.IsUnreadable(ex))
        {
            ServerLog.Log($"backlog: claude's normal settings could not be read ({ex.GetType().Name})");
            return new("Claude's settings can't be read at the moment", Final: false);
        }

        Problem? missing = null;
        var outcome = ClaudeWorktreeTrust.Edit.Failed;
        if (KeepToOwner(accountConfig))
            outcome = await ClaudeWorktreeTrust.EditAsync(accountConfig, config =>
            {
                missing = !onboarded && !ClaudeWorktreeTrust.IsYes(config[Onboarded])
                    ? new("Claude Code's first-run page is not done yet. Start claude once yourself, then try again", Final: true)
                    : !trusted && !IsTrusted(config, folder)
                        ? new($"You have not told Claude Code to trust {folder}. Start claude there once and answer its trust question, then try again", Final: true)
                        : null;
                if (missing is not null || ClaudeWorktreeTrust.Trust(config, folder) is not { } changed) return null;
                if (ClaudeWorktreeTrust.IsYes(config[Onboarded])) return changed;
                config[Onboarded] = true;
                return true;
            }, ct, waitAtMost).ConfigureAwait(false);
        return outcome switch
        {
            ClaudeWorktreeTrust.Edit.Done => null,
            ClaudeWorktreeTrust.Edit.Refused => missing ?? new("The Claude account's settings are not laid out as known, so they were left alone: " + accountConfig, Final: true),
            _ => new("The Claude account's settings could not be changed at the moment", Final: false),
        };
    }

    private static bool IsReady(string accountConfig, string folder)
    {
        try
        {
            return File.Exists(accountConfig) && ClaudeWorktreeTrust.Read(accountConfig) is { } config
                && ClaudeWorktreeTrust.IsYes(config[Onboarded]) && IsTrusted(config, folder);
        }
        catch (Exception ex) when (ClaudeWorktreeTrust.IsUnreadable(ex)) { return false; }
    }

    /// <summary>Whether Claude would not ask about the folder: it, or one it is in, is trusted (2.1.358).</summary>
    private static bool IsTrusted(JsonObject? config, string folder)
    {
        if (config?["projects"] is not JsonObject projects) return false;
        for (var at = folder; !string.IsNullOrEmpty(at); at = Path.GetDirectoryName(at))
            if (projects[ClaudeWorktreeTrust.KeyOf(at)] is JsonObject project && ClaudeWorktreeTrust.IsYes(project["hasTrustDialogAccepted"])) return true;
        return false;
    }

    /// <summary>The file is there and only its owner reads it: made so, or made stricter. What replaces it later keeps that.</summary>
    private static bool KeepToOwner(string configFile)
    {
        try
        {
            if (!File.Exists(configFile))
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnersAlone;
                using var made = new FileStream(configFile, options);
                made.Write("{}"u8);
            }
            else if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(configFile) != OwnersAlone) File.SetUnixFileMode(configFile, OwnersAlone);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"backlog: claude's account settings could not be kept to their owner ({ex.GetType().Name})");
            return false;
        }
    }
}
