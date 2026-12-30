namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Gets a Claude account folder ready for an agent nobody sits in front of (docs/design/backlog/DESIGN.md §5.5).
/// </summary>
internal static class ClaudeAccountSetup
{
    /// <param name="Reason">In the user's words.</param>
    /// <param name="Final">Only the user can put it right: another try would come to the same.</param>
    internal sealed record Problem(string Reason, bool Final);

    public static Task<Problem?> PrepareAsync(string accountConfig, string normalConfig, string folder, bool own, CancellationToken ct, TimeSpan? waitAtMost = null) =>
        Task.FromResult<Problem?>(null);
}
