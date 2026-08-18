
/// <summary>
/// A way the agent says it can be authenticated, from the <c>initialize</c> result.
/// Most are instructions for the user rather than something a client can perform — opencode's
/// is "Run `opencode auth login` in the terminal" — so the description is shown verbatim.
/// </summary>
public sealed class AcpAuthMethod
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
}
