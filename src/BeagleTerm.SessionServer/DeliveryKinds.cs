namespace BeagleTerm.SessionServer;

/// <summary>
/// Everything that may wait here for another host (docs/features/process-messaging.md, "Answers and settings"). The list is fixed: the
/// daemon that saves an item checks it, and so does the daemon the item is handed to. A courier names a kind and can add none.
///
/// <para>
/// What is not on it is refused at once when its host is away, and the user keeps what they typed: a permission prompt in a chat, a program's question,
/// an edit offer, a question of BeagleTerm itself (a secret, a takeover), what a chat may do, review rules, commands a host runs on its own.
/// Each of those must be seen as it stands now, or allows something.
/// </para>
/// </summary>
internal static class DeliveryKinds
{
    /// <summary>A message from a terminal to a terminal.</summary>
    internal const string Message = DeliveryStore.KindMessage;
    /// <summary>The user's answer to a question in the Inbox: a notice's, or a page's (<c>post.answer</c>).</summary>
    internal const string Answer = "answer";
    /// <summary>The name of a desktop (<c>desktop.rename</c>).</summary>
    internal const string DesktopName = "setting.desktop-name";
    /// <summary>Whether a project is pinned (<c>project.pin</c>).</summary>
    internal const string ProjectPin = "setting.project-pin";

    /// <summary>What the user gives, rather than a terminal.</summary>
    internal static readonly IReadOnlySet<string> Given = new HashSet<string>(StringComparer.Ordinal) { Answer, DesktopName, ProjectPin };

    internal static bool IsSetting(string kind) => kind is DesktopName or ProjectPin;

    /// <summary>What a paired phone or browser may give. Never a setting.</summary>
    internal static bool ForDevices(string kind) => kind == Answer;

    internal static readonly string GivenSql = string.Join(", ", Given.Select(k => $"'{k}'"));
}
