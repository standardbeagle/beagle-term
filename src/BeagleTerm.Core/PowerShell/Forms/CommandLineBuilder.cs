using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell.Forms;

/// <summary>A form's values as the command line they mean, and what still stops it from running.</summary>
public sealed record FormBuild(string CommandLine, List<string> Missing, List<FormProblem> Problems, bool UsesSelection)
{
    /// <summary>Nothing mandatory missing and no value refused.</summary>
    public bool Ready => Missing.Count == 0 && Problems.Count == 0;
}

public sealed record FormProblem(string Parameter, string Message);

/// <summary>
/// Turns a form's values into the exact command line, the one decision of how each kind of value is written —
/// strings single-quoted with every quote doubled, numbers checked against <c>ValidateRange</c>, enum values against
/// their set, a switch as its bare name — so what the form shows is what runs and what history records.
///
/// <para>Values (one JSON value per parameter name):</para>
/// <list type="bullet">
/// <item>a string, number, boolean, or array of them, written by the parameter's kind;</item>
/// <item><c>{ "$sel": true }</c> on a pipeline parameter: the line starts <c>$sel | </c> and the parameter is left to
/// the pipeline;</item>
/// <item><c>{ "$expr": "…" }</c>: the user's own PowerShell expression, written as typed (a variable, a subexpression)
/// — exactly what typing it on the command line would do;</item>
/// <item><c>"prompt"</c> for a credential or secure string: <c>(Get-Credential)</c> / <c>(Read-Host -AsSecureString)</c>,
/// so no secret is ever in the line.</item>
/// </list>
/// Parameters are always written by name: a form's line should read the same as the form.
/// <para>
/// A command that takes free text after its name — a native program, or a function that reads <c>$args</c>
/// (<see cref="ArgumentStyle.TakesFreeText"/>) — has one more value, <see cref="ArgumentsKey"/>: the words to put after
/// it, written as typed (exactly what typing them on the command line would do), on one line.
/// </para>
/// </summary>
public static class CommandLineBuilder
{
    public const int MaxValueChars = 8192;

    /// <summary>
    /// The value holding a free-text command's arguments. No parameter can be named this: a parameter name is a
    /// variable name, and <c>$</c> is not part of one.
    /// </summary>
    public const string ArgumentsKey = "$args";
    private static readonly TimeSpan PatternBudget = TimeSpan.FromMilliseconds(100);

    public static FormBuild Build(CommandFormSchema schema, string? setName, IReadOnlyDictionary<string, JsonElement> values)
    {
        var set = schema.ParameterSets.FirstOrDefault(s => string.Equals(s.Name, setName, StringComparison.OrdinalIgnoreCase))
                  ?? schema.ParameterSets.FirstOrDefault(s => s.IsDefault)
                  ?? schema.ParameterSets.FirstOrDefault();

        var line = new StringBuilder();
        var missing = new List<string>();
        var problems = new List<FormProblem>();
        var usesSelection = false;
        var args = new StringBuilder();

        var ordered = (set?.Parameters ?? []).OrderBy(p => p.Position ?? int.MaxValue).ToList();
        foreach (var p in ordered)
        {
            if (!values.TryGetValue(p.Name, out var value) || IsEmpty(value))
            {
                if (p.Mandatory) missing.Add(p.Name);
                continue;
            }

            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("$sel", out var sel) && sel.ValueKind == JsonValueKind.True)
            {
                if (!(p.ValueFromPipeline || p.ValueFromPipelineByPropertyName))
                {
                    problems.Add(new FormProblem(p.Name, $"-{p.Name} does not take pipeline input"));
                    continue;
                }
                if (usesSelection)
                {
                    problems.Add(new FormProblem(p.Name, "Only one parameter can take the selection"));
                    continue;
                }
                usesSelection = true;
                continue;
            }

            if (p.Kind == FormKind.Switch)
            {
                if (value.ValueKind == JsonValueKind.True) args.Append(" -").Append(p.Name);
                else if (value.ValueKind != JsonValueKind.False) problems.Add(new FormProblem(p.Name, "A switch is on or off"));
                continue;
            }

            var text = Format(p, value, out var problem);
            if (problem is not null) { problems.Add(new FormProblem(p.Name, problem)); continue; }
            if (text is null) { if (p.Mandatory) missing.Add(p.Name); continue; }
            args.Append(" -").Append(p.Name).Append(p.Kind == FormKind.Bool ? ":" : " ").Append(text);
        }

        if (values.TryGetValue(ArgumentsKey, out var free) && !IsEmpty(free))
        {
            var text = free.ValueKind == JsonValueKind.String ? free.GetString()!.Trim() : null;
            if (!ArgumentStyle.TakesFreeText(schema.Arguments))
                problems.Add(new FormProblem(ArgumentsKey, $"{schema.Name} takes no free arguments"));
            else if (text is null)
                problems.Add(new FormProblem(ArgumentsKey, "Arguments are text"));
            else if (text.Length > MaxValueChars)
                problems.Add(new FormProblem(ArgumentsKey, "Too long"));
            else if (text.Contains('\n') || text.Contains('\r'))
                problems.Add(new FormProblem(ArgumentsKey, "Arguments go on one line"));
            else if (text.Length > 0)
                args.Append(' ').Append(text);
        }

        if (usesSelection) line.Append("$sel | ");
        line.Append(CommandName(schema.Name)).Append(args);
        return new FormBuild(line.ToString(), missing, problems, usesSelection);
    }

    /// <summary>A command name as typed, or <c>&amp; '…'</c> when it is not a bare word (a path with spaces).</summary>
    public static string CommandName(string name) =>
        Regex.IsMatch(name, @"^[\w\-.\\/:]+$") ? name : "& " + Quote(name);

    /// <summary>A single-quoted literal: every kind of single quote doubled, so nothing in it is ever code.</summary>
    public static string Quote(string value) => ObjectEditMap.Quote(value);

    private static bool IsEmpty(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => true,
        JsonValueKind.String => value.GetString()!.Length == 0,
        JsonValueKind.Array => value.GetArrayLength() == 0,
        _ => false,
    };

    private static string? Format(CommandFormParameter p, JsonElement value, out string? problem)
    {
        problem = null;
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("$expr", out var expr) && expr.ValueKind == JsonValueKind.String)
            {
                var raw = expr.GetString()!.Trim();
                if (raw.Length == 0) return null;
                if (raw.Length > MaxValueChars) { problem = "Too long"; return null; }
                return raw.StartsWith('(') || raw.StartsWith('$') || raw.StartsWith('@') || raw.StartsWith('{') ? raw : $"({raw})";
            }
            problem = "Not a value this form understands";
            return null;
        }

        if (p.IsArray || p.Multiple)
        {
            var items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [value];
            var parts = new List<string>();
            foreach (var item in items.Take(1000))
            {
                if (IsEmpty(item)) continue;
                var one = FormatOne(p, item, out problem);
                if (problem is not null) return null;
                if (one is not null) parts.Add(one);
            }
            if (parts.Count == 0) return null;
            // A [Flags] enum is one value naming several: 'Read,Write'.
            if (p.Multiple && !p.IsArray)
                return parts.Count == 1 ? parts[0] : Quote(string.Join(",", parts.Select(Unquote)));
            return string.Join(", ", parts);
        }
        return FormatOne(p, value, out problem);
    }

    private static string Unquote(string quoted) => quoted.Length >= 2 && quoted[0] == '\'' ? quoted[1..^1].Replace("''", "'") : quoted;

    private static string? FormatOne(CommandFormParameter p, JsonElement value, out string? problem)
    {
        problem = null;
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
        if (text is null) { problem = "Not a value this form understands"; return null; }
        if (text.Length > MaxValueChars) { problem = "Too long"; return null; }

        switch (p.Kind)
        {
            case FormKind.Bool:
                if (bool.TryParse(text, out var b)) return b ? "$true" : "$false";
                problem = "Use true or false";
                return null;

            case FormKind.Integer:
            case FormKind.Number:
                var integer = p.Kind == FormKind.Integer;
                if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
                    || (integer && (n != Math.Floor(n) || Math.Abs(n) > 9e15)))
                {
                    problem = integer ? "Enter a whole number" : "Enter a number";
                    return null;
                }
                if (p.Min is { } min && n < min) { problem = $"At least {min.ToString(CultureInfo.InvariantCulture)}"; return null; }
                if (p.Max is { } max && n > max) { problem = $"At most {max.ToString(CultureInfo.InvariantCulture)}"; return null; }
                return n.ToString(integer ? "0" : "R", CultureInfo.InvariantCulture);

            case FormKind.Enum:
                var match = p.ValidValues?.FirstOrDefault(v => string.Equals(v, text, StringComparison.OrdinalIgnoreCase));
                if (match is null) { problem = $"One of: {string.Join(", ", (p.ValidValues ?? []).Take(12))}"; return null; }
                return Quote(match);

            case FormKind.Credential:
                if (text == "prompt") return "(Get-Credential)";
                // A user name: Get-Credential asks for the password, the line never holds it.
                return $"(Get-Credential -UserName {Quote(text)})";

            case FormKind.SecureString:
                if (text == "prompt") return $"(Read-Host -AsSecureString -Prompt {Quote(p.Name)})";
                problem = "A secure string is asked for when the command runs";
                return null;

            case FormKind.ScriptBlock:
                var body = text.Trim();
                return body.StartsWith('{') ? body : "{ " + body + " }";

            case FormKind.Hashtable:
            case FormKind.Expression:
                var raw = text.Trim();
                if (p.Kind == FormKind.Hashtable && !raw.StartsWith("@{", StringComparison.Ordinal)) raw = "@{ " + raw + " }";
                return raw;

            case FormKind.DateTime:
                if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out _)
                    && !DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out _))
                {
                    problem = "Not a date";
                    return null;
                }
                return Quote(text.Trim());

            default: // string, path
                if (text.Contains('\n') || text.Contains('\r')) { problem = "One line only"; return null; }
                if (p.MinLength is { } lo && text.Length < lo) { problem = $"At least {lo} characters"; return null; }
                if (p.MaxLength is { } hi && text.Length > hi) { problem = $"At most {hi} characters"; return null; }
                if (p.Pattern is { } pattern)
                {
                    try
                    {
                        if (!Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase, PatternBudget))
                        {
                            problem = $"Must match {CommandHelpReader.Clip(pattern, 80)}";
                            return null;
                        }
                    }
                    catch (RegexMatchTimeoutException) { }
                    catch (ArgumentException) { }
                }
                return Quote(text);
        }
    }
}
