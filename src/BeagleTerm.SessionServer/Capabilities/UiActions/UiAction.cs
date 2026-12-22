using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.UiActions;

/// <summary>One action this host offers (docs/features/ui-actions.md). Immutable; a replace is a new record.</summary>
internal sealed record UiAction(
    string Id,
    string Title,
    string? Description,
    IReadOnlyList<string> Targets,
    string When,
    IReadOnlyList<string> Command,
    string Source,
    string? OwnerProcessId = null,
    string? OwnerName = null,
    string? InstalledBy = null)
{
    internal UiActionWire Wire(bool? applicable = null, string? reason = null) =>
        new(Id, Title, Description, Targets, When, Command, Source, OwnerProcessId, OwnerName, InstalledBy, applicable, reason);
}

/// <summary>What a caller asked to register, checked; the source and owner are the daemon's to add.</summary>
internal sealed record UiActionSpec(
    string Id, string Title, string? Description, IReadOnlyList<string> Targets, string When, IReadOnlyList<string> Command);

/// <summary>A request field that failed its rule: the message, the refusal reason and the field.</summary>
internal sealed record UiActionBad(string Message, string Reason, string Field);

/// <summary>The rules for every field an action carries. One place, so a file read back is held to what a register is.</summary>
internal static partial class UiActionText
{
    // No ':' — an installed action's id is its file name, and on NTFS "a:b.json" is a stream of the file "a".
    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,63}\z")]
    private static partial Regex IdPattern();

    /// <summary>Names Windows keeps for devices, with or without an extension: never a file name.</summary>
    [GeneratedRegex(@"^(con|prn|aux|nul|conin\$|conout\$|com[0-9]|lpt[0-9])(\..*)?\z")]
    private static partial Regex DeviceName();

    internal static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id) && !DeviceName().IsMatch(id) && !id.EndsWith('.');

    /// <summary>One line with control characters removed and whitespace collapsed; null when nothing is left.</summary>
    /// <summary>
    /// A command as the user is asked about it: every word, uncut, each JSON-quoted (control, bidi and other non-ASCII
    /// characters escaped, so nothing renders as something it is not), in a code fence its words cannot close.
    /// </summary>
    internal static string CommandBlock(IReadOnlyList<string> argv)
    {
        var line = string.Join(' ', argv.Select(a => System.Text.Json.JsonSerializer.Serialize(a)));
        var longest = 0;
        for (int i = 0, run = 0; i < line.Length; i++)
            longest = Math.Max(longest, run = line[i] == '`' ? run + 1 : 0);
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}\n{line}\n{fence}";
    }

    /// <summary>Whether a program is named relative to the folder it runs in (<c>./lint.sh</c>, <c>scripts/x</c>), not looked up on PATH.</summary>
    internal static bool IsFolderRelative(string program) =>
        !Path.IsPathRooted(program) && (program.Contains('/') || program.Contains('\\'));

    internal static string? OneLine(string? raw, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(Math.Min(raw.Length, max + 8));
        var space = false;
        foreach (var ch in raw)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
            if (sb.Length > max) break;
        }
        var s = sb.ToString().Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>The whole spec from a request's or a file's JSON object; null with <paramref name="bad"/> set when it fails.</summary>
    internal static UiActionSpec? Parse(JsonElement o, out UiActionBad? bad)
    {
        bad = null;
        string? S(string name) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var id = S("id");
        if (!IsValidId(id))
        {
            bad = new("id must be 1-64 of a-z 0-9 . _ : - starting with a letter or digit", "bad-id", "id");
            return null;
        }
        var rawTitle = S("title");
        var title = OneLine(rawTitle, UiActionRules.MaxTitleChars);
        if (title is null || title.Length > UiActionRules.MaxTitleChars)
        {
            bad = new($"title must be one line of 1-{UiActionRules.MaxTitleChars} characters", "bad-title", "title");
            return null;
        }
        var rawDescription = S("description");
        string? description = null;
        if (rawDescription is not null)
        {
            description = rawDescription.Trim();
            if (description.Length > UiActionRules.MaxDescriptionChars || description.Any(c => c == '\0'))
            {
                bad = new($"description must be at most {UiActionRules.MaxDescriptionChars} characters", "bad-description", "description");
                return null;
            }
            if (description.Length == 0) description = null;
        }

        var targets = new List<string>();
        if (o.TryGetProperty("targets", out var t) && t.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in t.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String || !UiActionRules.Targets.Contains(el.GetString()!))
                {
                    bad = new("each target must be palette, folder, project, worktree or host", "bad-target", "targets");
                    return null;
                }
                if (!targets.Contains(el.GetString()!)) targets.Add(el.GetString()!);
            }
        }
        if (targets.Count == 0)
        {
            bad = new("name at least one target: palette, folder, project, worktree or host", "bad-target", "targets");
            return null;
        }

        var when = S("when") ?? UiActionRules.WhenAny;
        if (!UiActionRules.Whens.Contains(when))
        {
            bad = new("when must be any, repo or worktree", "bad-when", "when");
            return null;
        }

        if (ParseArgv(o, "command", out var command) is { } badCommand)
        {
            bad = badCommand;
            return null;
        }
        if (command.Count == 0)
        {
            bad = new("command must name a program", "bad-command", "command");
            return null;
        }
        return new UiActionSpec(id!, title, description, targets, when, command);
    }

    /// <summary>An argv array (never a shell line), bounded; empty when absent.</summary>
    internal static UiActionBad? ParseArgv(JsonElement o, string name, out IReadOnlyList<string> argv)
    {
        var list = new List<string>();
        argv = list;
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var c) || c.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (c.ValueKind != JsonValueKind.Array)
            return new($"{name} must be an array of words (a program and its arguments), not a shell line", "bad-command", name);
        var total = 0;
        foreach (var el in c.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String)
                return new($"{name} must be an array of strings", "bad-command", name);
            var word = el.GetString()!;
            total += word.Length;
            if (word.Length > UiActionRules.MaxArgChars || word.Contains('\0') || list.Count >= UiActionRules.MaxArgs
                || total > UiActionRules.MaxCommandChars)
                return new($"{name} takes at most {UiActionRules.MaxArgs} words of at most {UiActionRules.MaxArgChars} characters", "bad-command", name);
            list.Add(word);
        }
        if (list.Count > 0 && list[0].Length == 0)
            return new($"{name} must name a program", "bad-command", name);
        return null;
    }
}
