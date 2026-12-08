using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// What one daemon tells the next about the terminals it hands over (docs/design/live-upgrade.md §4,
/// §5.4). Format <see cref="Format"/>; fields are only ever added within a format, and a reader
/// ignores what it does not know. Never logged: it carries every terminal's tokens.
/// </summary>
internal sealed record HandoverManifest
{
    /// <summary>The format of a handover by descriptors (Linux). A newer build that still reads 1 keeps accepting it.</summary>
    internal const int Format = 1;

    /// <summary>
    /// The format of a handover whose terminals live in the PTY host (§10): entries name a host session
    /// and the offset to resume from (<see cref="HostTerminal"/>) instead of descriptor indexes. A new
    /// number because a format-1 reader would take the absent descriptors for real ones.
    /// </summary>
    internal const int HostFormat = 2;

    /// <summary>Every format this build can read, offered in its <c>hello</c>.</summary>
    internal static readonly int[] ReadableFormats = [Format, HostFormat];

    public int FormatVersion { get; init; } = Format;
    public string DonorInstanceId { get; init; } = "";
    /// <summary>
    /// The donor's own predecessors, newest first (<see cref="SessionServer.PredecessorInstanceIds"/>), so a
    /// window that was away across two upgrades (A → B → C) still finds A in C's lineage. Absent from an
    /// older donor: the lineage then starts at the donor.
    /// </summary>
    public List<string>? DonorLineage { get; init; }
    public int DonorPid { get; init; }
    public string? DonorBuild { get; init; }
    public List<HandedProcess> Processes { get; init; } = [];
    public List<HandedSession> Sessions { get; init; } = [];
    public List<HandedManager> Managers { get; init; } = [];

    /// <summary>How many descriptors follow the manifest, in the order the entries index them.</summary>
    public int FdCount { get; init; }

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>A session manager that owns at least one handed-over terminal: rebuilt under the same id.</summary>
internal sealed record HandedManager(string Id, string? IndexKey, string ConnectionKind, string? ConnectionUri, string? Cwd);

/// <summary>A <c>process.*</c> PTY terminal.</summary>
internal sealed record HandedProcess
{
    public required string Id { get; init; }
    public required string SessionManagerId { get; init; }
    public required int Pid { get; init; }
    /// <summary>Index of the PTY master in the descriptor array.</summary>
    public required int MasterFd { get; init; }
    /// <summary>Index of the pidfd in the descriptor array, or -1 when the donor could not open one.</summary>
    public int Pidfd { get; init; } = -1;
    public required string Command { get; init; }
    public string[] Args { get; init; } = [];
    public string? Name { get; init; }
    public int Cols { get; init; }
    public int Rows { get; init; }
    public double? CellWidth { get; init; }
    public double? CellHeight { get; init; }
    public DateTime StartedAt { get; init; }
    public string? LaunchCwd { get; init; }
    /// <summary>The screen and scrollback as an attach paints them, base64 (<see cref="PtyScreen.TrySerialize"/>).</summary>
    public string? Screen { get; init; }
    public string? Token { get; init; }
    public string? QuestionToken { get; init; }
    public int? PaneNumber { get; init; }
    public int? PaneWindow { get; init; }
    public string? PaneTitle { get; init; }
    public string? PaneCwd { get; init; }
    public List<string>? Tags { get; init; }
    public string? ReportTo { get; init; }
    public string? ReportToCommand { get; init; }
    public string? ProvenParent { get; init; }
    public string? EndWithParentLabel { get; init; }
    public bool RunOnce { get; init; }
    public bool EndsWithParent { get; init; }
    public JsonElement? RelaunchSpec { get; init; }
    public int RelaunchAttempt { get; init; } = 1;
    public List<string>? PriorOperationIds { get; init; }
    public bool UnderJobParent { get; init; }
    /// <summary>The exit status, when the donor had already collected it.</summary>
    public int? ExitCode { get; init; }
    /// <summary>Format 2: where the terminal lives in the PTY host, and the offset its successor resumes from.</summary>
    public HostTerminal? Host { get; init; }
    /// <summary>
    /// The tman bookings this host's daemon holds for the terminal (its agent slot, its own reservations), or was
    /// handed and has not booked yet. A hold is owned by the donor's pid and cannot move: the donor releases it once
    /// the successor serves, and the adopter books it again under its own pid, once, after the donor has gone.
    /// Absent for a terminal with none, and from an older donor (nothing is booked again).
    /// </summary>
    public List<HandedSlot>? Slots { get; init; }
}

/// <summary>One of a handed terminal's tman bookings: what to book again, and whether it is bound to the terminal or held by it.</summary>
internal sealed record HandedSlot(string Kind, string? Queue, double? Cores, long? MemMb, int? Slots,
    string? Program, string? AgentLabel, string? Parent, string? AgentSession, bool Bound, string? HolderName);

/// <summary>A <c>session.*</c> PTY session.</summary>
internal sealed record HandedSession
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Command { get; init; }
    public required string Cwd { get; init; }
    public required int Pid { get; init; }
    public required int MasterFd { get; init; }
    public int Pidfd { get; init; } = -1;
    public int Cols { get; init; }
    public int Rows { get; init; }
    public string? Screen { get; init; }
    public int? ExitCode { get; init; }
    /// <summary>Format 2: where the terminal lives in the PTY host, and the offset its successor resumes from.</summary>
    public HostTerminal? Host { get; init; }
}

/// <summary>
/// A terminal held by the PTY host: its pipe, its session there, and the absolute output offset of the
/// first byte the donor's screen does not include — the successor attaches from exactly there.
/// </summary>
internal sealed record HostTerminal(string Pipe, uint Session, long Offset);
