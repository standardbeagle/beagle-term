namespace BeagleTerm.SessionServer;

/// <summary>
/// Bounds on the terminal geometry a client may ask for.
///
/// <para>
/// Every PTY carries a <see cref="PtyScreen"/>, and the emulator allocates
/// <c>cols × (rows + scrollback)</c> cells up front on construction and resize. Positive
/// dimensions went straight through, so one <c>process.resize</c> with large numbers could make
/// the daemon allocate gigabytes — and that daemon holds every live session. Validate before
/// allocating (AGENTS.md, Security requirements §2).
/// </para>
/// <para>
/// The caps are far above any real screen: a 7680-pixel-wide display at a 4-pixel font is under
/// 2000 columns. The cell cap is what bounds memory; the per-axis caps reject absurd shapes the
/// product could still squeeze under it.
/// </para>
/// </summary>
internal static class TerminalGeometry
{
    public const int MaxCols = 2000;
    public const int MaxRows = 1000;
    public const int MaxCells = 1_000_000;

    public const string InvalidMessage = "Missing or invalid 'cols' and/or 'rows' parameter";

    public static bool IsValid(int cols, int rows)
        => cols is > 0 and <= MaxCols
           && rows is > 0 and <= MaxRows
           && (long)cols * rows <= MaxCells;

    public static bool IsValid(int? cols, int? rows)
        => cols is { } c && rows is { } r && IsValid(c, r);
}
