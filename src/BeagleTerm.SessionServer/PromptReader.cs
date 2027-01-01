using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer;

/// <summary>What sort of question a program's own menu asks (<see cref="PromptReader"/>).</summary>
internal enum PromptKind
{
    /// <summary>Claude Code asks whether it may work in a folder it has not been allowed in yet.</summary>
    FolderTrust,
    /// <summary>Claude Code asks before it does one thing: run a command, change a file, start on a plan.</summary>
    Permission,
    /// <summary>Claude Code asks about its own settings, such as setting up auto mode. It asks for no permission.</summary>
    Setup,
    /// <summary>Claude Code says that the session was started with another account, and asks whether and how to go on with it.</summary>
    Account,
}

/// <summary>One choice as the program offers it: its exact words, and the text it hangs under them.</summary>
internal sealed record PromptChoice(string Label, string? Note);

/// <summary>
/// A question read off a terminal's screen, whole. <paramref name="Highlighted"/> is the choice Enter would take now; it is
/// no part of what the question IS, so it is not in the <paramref name="Fingerprint"/>.
/// </summary>
internal sealed record ReadPrompt(PromptKind Kind, string Question, IReadOnlyList<string> Detail,
    IReadOnlyList<PromptChoice> Choices, int Highlighted, string Fingerprint);

/// <summary>
/// Reads the question an agent's own menu asks, with every choice it offers, so that the user can answer it from the
/// project panel or the phone (<c>process.answerPrompt</c>). It answers null unless it is certain of all of it: a null
/// costs the user one press (they answer in the terminal), a wrong read could approve what they never saw.
///
/// <para>So it reads only menus it knows by shape, and only when the whole dialog is on the screen:</para>
/// <list type="bullet">
/// <item>Claude Code only: "Trust this folder?", the "Do you want to …?" / "Would you like to …?" menus, and the questions
/// about its own setup listed in <see cref="SetupQuestions"/>, and that a session belongs to another account.</item>
/// <item>The menu is the last thing on the screen; below it come key hints and nothing else.</item>
/// <item>A permission or setup dialog is read from its own top edge down. The edge starts in the first column. Text inside a
/// dialog never does, so a command that prints a line of dashes cannot hide what stands above it.</item>
/// <item>A dialog that says it left lines out, one with a choice that opens a text field, and one with characters that do
/// not show (which can make a command read as another) are not read.</item>
/// </list>
/// </summary>
internal static class PromptReader
{
    internal const string TrustQuestion = "Trust this folder?";
    internal const string TrustYes = "Yes, I trust this folder";
    internal const string TrustNo = "No, exit";

    /// <summary>
    /// What Claude Code asks about its own setup and a menu can answer. Not here: "Teach auto mode about your environment?",
    /// a form of switches, and the review of what it found, which saves rules for every session and is longer than the screen.
    /// Nor "Switch to bypass permissions?": it ends all later questions, and nobody has captured what stands with it.
    /// </summary>
    private static readonly string[] SetupQuestions =
    [
        "Auto mode can learn your environment: set it up?",
        "You already have auto-mode entries — add to them, or start fresh?",
        "Use auto mode instead?",
        "Make auto mode your default permission mode?",
    ];

    private const int MaxDetailLines = 30;
    private const int MaxTrustLines = 12;
    private const int MaxChoices = 9;
    private const int MaxChars = 4000;
    private static readonly TimeSpan RegexBound = TimeSpan.FromMilliseconds(250);

    private static readonly Regex Pointer = R(@"^(\s*)[❯›](\s+)(?:(\d)\.\s+)?(\S.*)$");
    private static readonly Regex Numbered = R(@"^\s*(\d)\.\s+(\S.*)$");
    /// <summary>
    /// One of the hints under a menu, "Esc to cancel · Tab to amend": each names a key first. An arrow that is no key ("↑/↓ to
    /// navigate") stands for rows that are not shown: "↓ 3. Cancel", "↑ 10 more lines".
    /// </summary>
    private static readonly Regex KeyHint = R(@"^\(?(?:(?:esc|enter|tab|shift|ctrl|alt|space)\b|[↑↓←→][↑↓←→/ ]*to\b)", RegexOptions.IgnoreCase);
    private static readonly Regex Asks = R(@"^(?:Do you want to|Would you like to)\b.*\?$");
    private static readonly Regex LeftOut = R(@"(?:…|\.{3})\s*\+?\d+ (?:more )?lines?\b|\+\d+ (?:more )?lines?\b|\bto expand\b|\btruncated\b|[↑↓]\s*\d+ more\b|\bneeds a taller window\b|\bprompt is waiting under this one\b", RegexOptions.IgnoreCase);
    private static readonly Regex Path = R(@"^(?:/|~(?:[/\\]|$)|[A-Za-z]:[\\/]|\\\\)");

    /// <summary>A link's words after a sentence: they lead nowhere outside the terminal.</summary>
    private static readonly Regex LinkWords = R(@"(?<=[.!?])\s+Learn more$");

    private static Regex R(string pattern, RegexOptions options = RegexOptions.None) =>
        new(pattern, options | RegexOptions.CultureInvariant, RegexBound);

    /// <summary>The question on <paramref name="frame"/>, or null when it cannot be read with certainty.</summary>
    /// <param name="agent">The program the terminal runs, as the daemon detected it.</param>
    public static ReadPrompt? Read(string? agent, WatchFrame frame)
    {
        if (!string.Equals(agent, "claude", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            return Rows(frame) is { } rows ? Read(rows) : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static ReadPrompt? Read(List<Row> rows)
    {
        if (Menu(rows) is not { } menu || !OnlyKeyHintsAfter(rows, menu.End)) return null;
        var labels = menu.Choices.Select(c => c.Label).ToList();
        if (labels.Any(l => l.StartsWith("Type ", StringComparison.OrdinalIgnoreCase))) return null;
        var trust = labels.Count == 2 && labels.Contains(TrustYes) && labels.Contains(TrustNo);
        var setup = trust ? null : KnownQuestion(rows, menu);
        var asked = trust ? Trust(rows, menu.Start)
            : setup is not null ? setup
            : menu.IsNumbered && labels[0].StartsWith("Yes", StringComparison.Ordinal) ? Permission(rows, menu.Start)
            : null;
        if (asked is not var (question, detail)) return null;

        var text = new StringBuilder("claude\n").Append(question);
        foreach (var line in detail) text.Append('\n').Append(line);
        foreach (var c in menu.Choices) text.Append("\n\u0001").Append(c.Label).Append('\u0002').Append(c.Note);
        if (text.Length > MaxChars) return null;
        if (!Shows(question) || !detail.All(Shows) || !menu.Choices.All(c => Shows(c.Label) && Shows(c.Note ?? ""))) return null;
        return new ReadPrompt(trust ? PromptKind.FolderTrust : setup is not null ? (question == ActivityClassifier.AccountQuestion ? PromptKind.Account : PromptKind.Setup) : PromptKind.Permission, question, detail, menu.Choices, menu.Highlighted,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))));
    }

    /// <param name="Text">Its text, without the side edges of a box around it.</param>
    /// <param name="IsEdge">The top or bottom edge of a dialog, drawn from the first column.</param>
    private readonly record struct Row(string Text, bool IsEdge)
    {
        public bool IsBlank => !IsEdge && string.IsNullOrWhiteSpace(Text);
        public int Indent => Text.Length - Text.TrimStart().Length;
    }

    /// <summary>The screen's lines, each soft-wrapped one put together again; null when that cannot be done exactly.</summary>
    private static List<Row>? Rows(WatchFrame frame)
    {
        var rows = new List<Row>(frame.Lines.Length);
        for (var i = 0; i < frame.Lines.Length; i++)
        {
            var line = frame.Lines[i];
            while (frame.IsWrapped(i + 1) && i + 1 < frame.Lines.Length)
            {
                // Rows come without their trailing blanks: how many there were is certain only where a character is a column.
                if (line.Length % frame.Cols != 0 || line.Length == 0)
                {
                    if (line.Any(c => c >= 0x1100)) return null;
                    line = line.PadRight((line.Length / frame.Cols + 1) * frame.Cols);
                }
                line += frame.Lines[++i];
            }
            rows.Add(RowOf(line.TrimEnd()));
        }
        return rows;
    }

    private static Row RowOf(string line)
    {
        if (line.Length >= 10 && line[0] is '─' or '━' or '▔' or '╭' or '╰' or '┌' or '└'
            && line.AsSpan(1).IndexOfAnyExcept("─━▔╮╯┐┘") < 0) return new Row(line, IsEdge: true);
        if (line.Length >= 2 && line[0] is '│' or '|' && line[^1] == line[0]) line = " " + line[1..^1].TrimEnd();
        return new Row(line, IsEdge: false);
    }

    private readonly record struct MenuRows(int Start, int End, IReadOnlyList<PromptChoice> Choices, int Highlighted, bool IsNumbered);

    /// <summary>
    /// The last menu on the screen: the row its pointer stands on, and the choices above and below it in the same column.
    /// Text deeper than a choice belongs to the choice above it.
    /// </summary>
    private static MenuRows? Menu(List<Row> rows)
    {
        var at = rows.FindLastIndex(r => !r.IsEdge && Pointer.IsMatch(r.Text));
        if (at < 0) return null;
        var pointer = Pointer.Match(rows[at].Text);
        var numbered = pointer.Groups[3].Success;
        var column = (numbered ? pointer.Groups[3] : pointer.Groups[4]).Index;

        var start = at;
        while (start > 0 && !rows[start - 1].IsEdge && !rows[start - 1].IsBlank && rows[start - 1].Indent >= column
               && !(numbered && LabelAt(rows[start], start == at)?.Number == 1)) start--;
        var end = at + 1;
        while (end < rows.Count && !rows[end].IsEdge && !rows[end].IsBlank && rows[end].Indent >= column) end++;

        var labels = new List<(string Label, List<string> Note)>();
        var highlighted = -1;
        for (var i = start; i < end; i++)
        {
            if (LabelAt(rows[i], i == at) is { } found)
            {
                if (numbered && found.Number != labels.Count + 1) return null;
                if (i == at) highlighted = labels.Count;
                labels.Add((found.Label, []));
            }
            else if (labels.Count == 0) return null;
            else labels[^1].Note.Add(rows[i].Text.Trim());
        }
        if (labels.Count is < 2 or > MaxChoices || labels.Select(l => l.Label).Distinct(StringComparer.Ordinal).Count() != labels.Count) return null;
        return new MenuRows(start, end,
            labels.Select(l => new PromptChoice(l.Label, l.Note.Count == 0 ? null : string.Join(' ', l.Note))).ToList(), highlighted, numbered);

        (int Number, string Label)? LabelAt(Row row, bool pointed)
        {
            if (pointed) return (numbered ? pointer.Groups[3].Value[0] - '0' : 0, pointer.Groups[4].Value.TrimEnd());
            if (row.Indent != column) return null;
            if (!numbered) return (0, row.Text.Trim());
            return Numbered.Match(row.Text) is { Success: true } m ? (m.Groups[1].Value[0] - '0', m.Groups[2].Value.TrimEnd()) : null;
        }
    }

    private static bool OnlyKeyHintsAfter(List<Row> rows, int from) =>
        rows.Skip(from).All(r => r.IsEdge || r.IsBlank || r.Text.Split('·', '•').All(hint => KeyHint.IsMatch(hint.Trim())));

    private static (string Question, IReadOnlyList<string> Detail)? Trust(List<Row> rows, int menu)
    {
        for (var i = menu - 1; i >= 0 && menu - i <= MaxTrustLines * 2; i--)
        {
            if (rows[i].IsEdge) return null;
            if (rows[i].Text.Trim() != TrustQuestion) continue;
            var detail = rows.GetRange(i + 1, menu - i - 1).Where(r => !r.IsBlank).Select(r => r.Text.Trim())
                .Select(d => Path.IsMatch(d) ? d : LinkWords.Replace(d, "")).ToList();
            return detail.Count is > 0 and <= MaxTrustLines && detail.Any(d => Path.IsMatch(d)) && !detail.Any(d => LeftOut.IsMatch(d))
                ? (TrustQuestion, detail) : null;
        }
        return null;
    }

    /// <summary>A known question that is the first thing under the dialog's top edge, over one or more rows, and all that follows it.</summary>
    private static (string Question, IReadOnlyList<string> Detail)? KnownQuestion(List<Row> rows, MenuRows menu)
    {
        // Without numbers a choice that stands apart would not be missed. The account question has none; its choices were captured
        // from Claude Code 2.1.358, in one block, and they differ with the account.
        string[] known = menu.IsNumbered ? SetupQuestions : [ActivityClassifier.AccountQuestion];
        var at = menu.Start - 1;
        while (at >= 0 && !rows[at].IsEdge) at--;
        if (at < 0) return null; // its beginning is not on the screen
        at++;
        while (at < menu.Start && rows[at].IsBlank) at++;
        var question = "";
        for (; at < menu.Start && !rows[at].IsBlank && !known.Contains(question, StringComparer.Ordinal); at++)
            question = (question + " " + rows[at].Text.Trim()).TrimStart();
        if (!known.Contains(question, StringComparer.Ordinal)) return null;
        var detail = rows.GetRange(at, menu.Start - at).Where(r => !r.IsBlank).Select(r => r.Text.Trim()).ToList();
        return detail.Count <= MaxDetailLines && !detail.Any(d => LeftOut.IsMatch(d))
            && !menu.Choices.Any(c => LeftOut.IsMatch(c.Label) || c.Note is { } note && LeftOut.IsMatch(note)) ? (question, detail) : null;
    }

    private static (string Question, IReadOnlyList<string> Detail)? Permission(List<Row> rows, int menu)
    {
        var bottom = menu - 1;
        while (bottom >= 0 && rows[bottom].IsBlank) bottom--;
        // The question may take several rows, and may stand right under the text it is about: the shortest run that asks.
        string? question = null;
        var first = bottom;
        for (; first >= 0 && !rows[first].IsEdge && !rows[first].IsBlank; first--)
        {
            question = question is null ? rows[first].Text.Trim() : rows[first].Text.Trim() + " " + question;
            if (Asks.IsMatch(question)) break;
        }
        if (question is null || first < 0 || rows[first].IsEdge || !Asks.IsMatch(question)) return null;

        var top = first - 1;
        while (top >= 0 && !rows[top].IsEdge) top--;
        if (top < 0) return null; // its beginning is not on the screen
        // A dashed rule inside the dialog (around a diff) says nothing.
        var body = rows.GetRange(top + 1, first - top - 1).Where(r => r.IsBlank || r.Text.AsSpan().Trim().IndexOfAnyExcept("╌┄┈") >= 0).ToList();
        while (body.Count > 0 && body[0].IsBlank) body.RemoveAt(0);
        while (body.Count > 0 && body[^1].IsBlank) body.RemoveAt(body.Count - 1);
        if (body.Count is 0 or > MaxDetailLines || body.Any(r => LeftOut.IsMatch(r.Text))) return null;
        var indent = body.Where(r => !r.IsBlank).Min(r => r.Indent);
        return (question, body.Select(r => r.IsBlank ? "" : r.Text[indent..]).ToList());
    }

    /// <summary>Whether every character of it shows: no control or format character (a bidi override among them).</summary>
    private static bool Shows(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate || rune == Rune.ReplacementChar) return false;
        return true;
    }
}
