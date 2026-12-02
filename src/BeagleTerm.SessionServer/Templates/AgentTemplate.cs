using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Templates;

/// <summary>
/// A named, reusable agent role (<c>docs/guides/agent-templates.md</c>): the program to start and the
/// role it plays, so a caller starts a specialist with one name and a task. One <c>&lt;name&gt;.kdl</c>
/// file in <see cref="BeagleTermPaths.TemplatesDirectory"/> on the host whose daemon runs it.
///
/// <para>
/// Adding a field is one property here and one <c>case</c> in <see cref="AgentTemplateParser.Parse"/>
/// (e.g. a later <c>end-with-parent</c>: <c>bool EndWithParent</c> + <c>case "end-with-parent"</c>).
/// Unknown nodes are ignored, so a file written for a newer daemon still loads on an older one.
/// </para>
/// </summary>
internal sealed record AgentTemplate(
    string Name,
    string Description,
    IReadOnlyList<string> Command,
    string? Role,
    string? Cwd,
    IReadOnlyDictionary<string, string> Env,
    string? NamePrefix);

/// <summary>A template file that could not be used, and why — listed, never thrown out of a listing.</summary>
internal sealed record AgentTemplateProblem(string Name, string File, string Reason);

/// <summary>A file the parser refused. <see cref="Exception.Message"/> is fixed text safe to show a client.</summary>
internal sealed class AgentTemplateException(string reason) : Exception(reason);

/// <summary>The limits a template file and a task are held to, checked before anything is allocated for them.</summary>
internal static class AgentTemplateLimits
{
    /// <summary>A template file, in bytes.</summary>
    public const int MaxFileBytes = 64 * 1024;
    /// <summary>Templates read in one listing; the rest are reported, not read.</summary>
    public const int MaxTemplates = 100;
    /// <summary>Directory entries looked at when listing, so a huge directory cannot stall the daemon.</summary>
    public const int MaxDirectoryEntries = 1000;
    public const int MaxNameChars = 64;
    public const int MaxDescriptionChars = 500;
    public const int MaxArgs = 64;
    public const int MaxArgChars = 4096;
    /// <summary>
    /// The role, in chars. Role and task can land in ONE argument, so together they stay well under
    /// Linux's per-argument 128 KiB and Windows' 32767-char command line.
    /// </summary>
    public const int MaxRoleChars = 8 * 1024;
    public const int MaxTaskChars = 16 * 1024;
    public const int MaxEnv = 32;
    public const int MaxEnvValueChars = 4096;
}

internal static partial class AgentTemplateParser
{
    public const string TaskPlaceholder = "{task}";
    public const string RolePlaceholder = "{role}";
    public const string FileExtension = ".kdl";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvNamePattern();

    /// <summary>A template name: what its file is called, and what a caller passes. Also a valid tag suffix.</summary>
    public static bool IsValidName(string? name) => name is not null && NamePattern().IsMatch(name);

    /// <summary>
    /// Parses one template file. <paramref name="name"/> is the file name without <c>.kdl</c>; a
    /// <c>name</c> node in the file is ignored, the file name wins. Throws
    /// <see cref="AgentTemplateException"/> naming the first problem.
    /// </summary>
    public static AgentTemplate Parse(string name, string text)
    {
        if (!IsValidName(name))
            throw new AgentTemplateException("the file name is not a valid template name (letters, digits, '.', '_', '-'; at most 64)");

        string description = "";
        List<string>? command = null;
        string? role = null, cwd = null, namePrefix = null;
        var env = new Dictionary<string, string>(StringComparer.Ordinal);

        var reader = new KdlReader(text);
        try
        {
            while (reader.TryReadNode(out var node, out var value))
            {
                switch (node)
                {
                    case "description":
                        description = Required(node, value, AgentTemplateLimits.MaxDescriptionChars);
                        break;
                    case "command":
                        if (command is not null) throw new AgentTemplateException("'command' is given twice");
                        command = [];
                        if (value is not null) command.Add(value);
                        reader.ReadMoreArguments(command);
                        break;
                    case "role":
                        role = Required(node, value, AgentTemplateLimits.MaxRoleChars);
                        break;
                    case "cwd":
                        cwd = Required(node, value, AgentTemplateLimits.MaxArgChars);
                        break;
                    case "name-prefix":
                        namePrefix = Required(node, value, AgentTemplateLimits.MaxNameChars);
                        if (!IsValidName(namePrefix))
                            throw new AgentTemplateException("'name-prefix' must be letters, digits, '.', '_' or '-'");
                        break;
                    case "env":
                    {
                        var envArgs = new List<string>();
                        if (value is not null) envArgs.Add(value);
                        reader.ReadMoreArguments(envArgs);
                        AddEnv(env, envArgs);
                        break;
                    }
                    default:
                        // Forward compatibility: a field a newer daemon knows is skipped here, block and all.
                        reader.ReadMoreArguments([]);
                        reader.SkipBlock();
                        break;
                }
            }
            if (!reader.IsAtEnd())
                throw new AgentTemplateException("unexpected text: every line must be a node such as  description \"…\"");
        }
        catch (FormatException ex)
        {
            // KdlReader's own messages are fixed text ("Unterminated string literal", a position).
            throw new AgentTemplateException("not valid KDL: " + ex.Message);
        }

        if (command is null || command.Count == 0)
            throw new AgentTemplateException("'command' is required: the program and its arguments, each quoted");
        if (command.Count > AgentTemplateLimits.MaxArgs)
            throw new AgentTemplateException($"'command' has more than {AgentTemplateLimits.MaxArgs} arguments");
        foreach (var arg in command)
        {
            if (arg.Length > AgentTemplateLimits.MaxArgChars)
                throw new AgentTemplateException($"a 'command' argument is longer than {AgentTemplateLimits.MaxArgChars} characters");
            if (arg.Contains('\0'))
                throw new AgentTemplateException("a 'command' argument contains a NUL character");
        }
        if (command[0].Length == 0)
            throw new AgentTemplateException("'command' must start with the program to run");
        if (command[0].Contains(TaskPlaceholder, StringComparison.Ordinal) || command[0].Contains(RolePlaceholder, StringComparison.Ordinal))
            throw new AgentTemplateException("the program (the first 'command' argument) cannot be a placeholder");
        if (cwd is not null && !(cwd == "~" || cwd.StartsWith("~/", StringComparison.Ordinal) || Path.IsPathRooted(cwd)))
            throw new AgentTemplateException("'cwd' must be an absolute path or start with ~/");

        return new AgentTemplate(name, description, command, role, cwd, env, namePrefix);
    }

    private static string Required(string node, string? value, int maxChars)
    {
        if (value is null) throw new AgentTemplateException($"'{node}' needs a quoted string");
        if (value.Length > maxChars) throw new AgentTemplateException($"'{node}' is longer than {maxChars} characters");
        if (value.Contains('\0')) throw new AgentTemplateException($"'{node}' contains a NUL character");
        return value;
    }

    private static void AddEnv(Dictionary<string, string> env, List<string> args)
    {
        if (args.Count != 2) throw new AgentTemplateException("'env' takes a name and a value:  env \"NAME\" \"value\"");
        var (key, val) = (args[0], args[1]);
        if (!EnvNamePattern().IsMatch(key))
            throw new AgentTemplateException("an 'env' name must be letters, digits and '_', not starting with a digit");
        // BEAGLE_* is the daemon's own plumbing (process id, token, report-to): a template cannot forge it.
        if (key.StartsWith("BEAGLE_", StringComparison.OrdinalIgnoreCase))
            throw new AgentTemplateException("an 'env' name cannot start with BEAGLE_");
        if (val.Length > AgentTemplateLimits.MaxEnvValueChars || val.Contains('\0'))
            throw new AgentTemplateException($"an 'env' value must be at most {AgentTemplateLimits.MaxEnvValueChars} characters, without NUL");
        if (env.Count >= AgentTemplateLimits.MaxEnv && !env.ContainsKey(key))
            throw new AgentTemplateException($"more than {AgentTemplateLimits.MaxEnv} 'env' entries");
        env[key] = val;
    }
}

/// <summary>What a template and a task start: argv, never a shell line.</summary>
internal sealed record ExpandedTemplate(string Command, string[] Args, string? Cwd, IReadOnlyDictionary<string, string> Env);

/// <summary>
/// The one expander every caller goes through (<c>process.spawn {template}</c>, <c>pane.split {template}</c>).
///
/// <para>
/// Nothing here passes through a shell, and the task is never split: it lands in exactly one
/// argument. <c>{task}</c> and <c>{role}</c> are replaced in a single left-to-right pass, so a task
/// that itself contains <c>{role}</c>, quotes, <c>$()</c> or newlines is inserted as written and never
/// re-read. Rules: an argument that is exactly a placeholder whose value is empty is dropped (an
/// agent given <c>""</c> as its prompt is not the same as one given none); a role the command does not
/// place is put in front of the task, a blank line between; a task the command does not place is
/// appended as the last argument.
/// </para>
/// </summary>
internal static class AgentTemplateExpander
{
    public static ExpandedTemplate Expand(AgentTemplate template, string? task, string homeDirectory)
    {
        task ??= "";
        var role = template.Role ?? "";
        var argv = template.Command;
        var placesTask = false;
        var placesRole = false;
        for (var i = 1; i < argv.Count; i++)
        {
            placesTask |= argv[i].Contains(AgentTemplateParser.TaskPlaceholder, StringComparison.Ordinal);
            placesRole |= argv[i].Contains(AgentTemplateParser.RolePlaceholder, StringComparison.Ordinal);
        }

        var effectiveTask = !placesRole && role.Length > 0
            ? (task.Length > 0 ? role + "\n\n" + task : role)
            : task;

        var args = new List<string>(argv.Count + 1);
        for (var i = 1; i < argv.Count; i++)
        {
            var a = argv[i];
            if (a == AgentTemplateParser.TaskPlaceholder && effectiveTask.Length == 0) continue;
            if (a == AgentTemplateParser.RolePlaceholder && role.Length == 0) continue;
            args.Add(Substitute(a, role, effectiveTask));
        }
        if (!placesTask && effectiveTask.Length > 0) args.Add(effectiveTask);

        return new ExpandedTemplate(argv[0], args.ToArray(), ExpandHome(template.Cwd, homeDirectory), template.Env);
    }

    /// <summary>One pass: inserted text is never scanned again.</summary>
    internal static string Substitute(string arg, string role, string task)
    {
        if (arg.IndexOf('{') < 0) return arg;
        var sb = new StringBuilder(arg.Length + task.Length);
        for (var i = 0; i < arg.Length;)
        {
            if (string.CompareOrdinal(arg, i, AgentTemplateParser.TaskPlaceholder, 0, AgentTemplateParser.TaskPlaceholder.Length) == 0)
            {
                sb.Append(task);
                i += AgentTemplateParser.TaskPlaceholder.Length;
            }
            else if (string.CompareOrdinal(arg, i, AgentTemplateParser.RolePlaceholder, 0, AgentTemplateParser.RolePlaceholder.Length) == 0)
            {
                sb.Append(role);
                i += AgentTemplateParser.RolePlaceholder.Length;
            }
            else
            {
                sb.Append(arg[i]);
                i++;
            }
        }
        return sb.ToString();
    }

    internal static string? ExpandHome(string? path, string homeDirectory) => path switch
    {
        null => null,
        "~" => homeDirectory,
        _ when path.StartsWith("~/", StringComparison.Ordinal) => Path.Combine(homeDirectory, path[2..]),
        _ => path,
    };
}
