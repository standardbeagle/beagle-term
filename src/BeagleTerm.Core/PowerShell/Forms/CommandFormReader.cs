using System.Collections;
using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Security;

namespace BeagleTerm.PowerShell.Forms;

/// <summary>
/// Reads a command as a form (<see cref="CommandFormSchema"/>). Like <see cref="CommandHelpReader"/> it must run under
/// the session's exec gate, and every pipeline is bounded: a first <c>Get-Command</c> may autoload a module and a first
/// <c>Get-Help</c> loads the help system. An overrun gives the schema without help, or nothing.
///
/// <para>
/// Dynamic parameters (a provider's <c>-CodeSigningCert</c> under <c>Cert:\</c>, a function's <c>DynamicParam</c>
/// block) depend on the values of others, so the caller passes the positional values the user has filled in and the
/// command is read with them as its <c>-ArgumentList</c>; such a schema says <c>HasDynamicParameters</c> so the form
/// re-reads as those values change.
/// </para>
/// </summary>
public sealed class CommandFormReader
{
    internal const int MaxSets = 16;
    internal const int MaxParameters = 96;
    internal const int MaxExamples = 12;
    internal const int MaxExampleChars = 2000;
    internal const int MaxArguments = 8;

    private static readonly TimeSpan CommandBudget = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan HelpBudget = TimeSpan.FromMilliseconds(2500);

    private static readonly HashSet<string> CommonParameterNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Verbose", "Debug", "ErrorAction", "WarningAction", "InformationAction", "ProgressAction",
        "ErrorVariable", "WarningVariable", "InformationVariable", "OutVariable", "OutBuffer",
        "PipelineVariable", "WhatIf", "Confirm",
    };

    private readonly Runspace _runspace;

    public CommandFormReader(Runspace runspace) => _runspace = runspace ?? throw new ArgumentNullException(nameof(runspace));

    /// <summary>
    /// The form of <paramref name="name"/>, read with <paramref name="positionalValues"/> as the argument list when it
    /// has dynamic parameters; null when no such command exists.
    /// </summary>
    public CommandFormSchema? Read(string name, IReadOnlyList<string>? positionalValues = null, CancellationToken ct = default)
    {
        var info = GetCommand(name, null, ct);
        if (info is AliasInfo alias) info = alias.ResolvedCommand ?? alias.ReferencedCommand;
        if (info is null) return null;

        if (info is ApplicationInfo or not (CmdletInfo or FunctionInfo or ExternalScriptInfo))
            return new CommandFormSchema
            {
                Name = info.Name,
                CommandType = info.CommandType.ToString(),
                NoParameters = true,
                Arguments = CommandOrigin.ArgumentStyleOf(info),
                Path = (info as ApplicationInfo)?.Path,
            };

        var dynamic = HasDynamicParameters(info);
        if (dynamic && positionalValues is { Count: > 0 })
        {
            var withArgs = GetCommand(info is CmdletInfo c ? $"{c.ModuleName}\\{c.Name}".TrimStart('\\') : info.Name,
                positionalValues.Take(MaxArguments).ToArray(), ct);
            if (withArgs is not null and not AliasInfo) info = withArgs;
        }

        var defaults = DefaultsFromScript(info);
        var help = ReadHelp(info, ct);

        var sets = new List<CommandFormSet>();
        var hasCommon = false;
        IReadOnlyCollection<CommandParameterSetInfo> parameterSets;
        try { parameterSets = info.ParameterSets; }
        catch (Exception) { parameterSets = []; }

        foreach (var set in parameterSets.Take(MaxSets))
        {
            var parameters = new List<CommandFormParameter>();
            foreach (var p in set.Parameters)
            {
                if (CommonParameterNames.Contains(p.Name)) { hasCommon = true; continue; }
                if (parameters.Count >= MaxParameters) break;
                defaults.TryGetValue(p.Name, out var scriptDefault);
                help.Parameters.TryGetValue(p.Name, out var text);
                parameters.Add(Describe(p, scriptDefault ?? text.Default, CommandHelpReader.Clip(p.HelpMessage) ?? text.Description));
            }
            sets.Add(new CommandFormSet { Name = set.Name, IsDefault = set.IsDefault, Parameters = parameters });
        }
        // The default set first: it is the tab a form opens on.
        sets = sets.OrderByDescending(s => s.IsDefault).ToList();

        var (source, sourcePath) = CommandOrigin.SourceOf(info, _runspace);
        return new CommandFormSchema
        {
            Name = info.Name,
            CommandType = info.CommandType.ToString(),
            Module = CommandOrigin.ModuleName(info),
            Source = source,
            SourcePath = sourcePath,
            Arguments = CommandOrigin.ArgumentStyleOf(info),
            Synopsis = help.Synopsis,
            Description = help.Description,
            ParameterSets = sets,
            Examples = help.Examples,
            HasCommonParameters = hasCommon,
            HasDynamicParameters = dynamic,
        };
    }

    private CommandInfo? GetCommand(string name, object[]? arguments, CancellationToken ct) =>
        CommandHelpReader.InvokeBounded<CommandInfo>(_runspace, ps =>
        {
            ps.AddCommand("Microsoft.PowerShell.Core\\Get-Command").AddParameter("Name", name).AddParameter("ErrorAction", "Ignore");
            if (arguments is { Length: > 0 }) ps.AddParameter("ArgumentList", arguments);
            return ps;
        }, CommandBudget, ct).FirstOrDefault();

    internal static bool HasDynamicParameters(CommandInfo info) => info switch
    {
        CmdletInfo c => typeof(IDynamicParameters).IsAssignableFrom(c.ImplementingType),
        FunctionInfo f => f.ScriptBlock?.Ast is FunctionDefinitionAst { Body.DynamicParamBlock: not null }
                          || f.ScriptBlock?.Ast is ScriptBlockAst { DynamicParamBlock: not null },
        ExternalScriptInfo s => s.ScriptBlock?.Ast is ScriptBlockAst { DynamicParamBlock: not null },
        _ => false,
    };

    /// <summary>Defaults as the command's own <c>param()</c> block writes them: <c>$Count = 10</c> → <c>10</c>.</summary>
    internal static Dictionary<string, string> DefaultsFromScript(CommandInfo info)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ScriptBlock? block = info switch { FunctionInfo f => f.ScriptBlock, ExternalScriptInfo s => s.ScriptBlock, _ => null };
        IReadOnlyCollection<ParameterAst> parameters = block?.Ast switch
        {
            FunctionDefinitionAst fd => fd.Body.ParamBlock?.Parameters ?? fd.Parameters ?? (IReadOnlyCollection<ParameterAst>)[],
            // function f($a) { } keeps its parameters on the definition, not in the body's param block
            ScriptBlockAst { ParamBlock: null, Parent: FunctionDefinitionAst fd } => fd.Parameters ?? (IReadOnlyCollection<ParameterAst>)[],
            ScriptBlockAst sb => sb.ParamBlock?.Parameters ?? (IReadOnlyCollection<ParameterAst>)[],
            _ => [],
        };
        foreach (var p in parameters)
        {
            if (p.DefaultValue is null) continue;
            result[p.Name.VariablePath.UserPath] = CommandHelpReader.Clip(p.DefaultValue.Extent.Text, 200)!;
        }
        return result;
    }

    internal static CommandFormParameter Describe(CommandParameterInfo p, string? defaultText, string? description)
    {
        var type = p.ParameterType;
        var isArray = type.IsArray && type != typeof(byte[]);
        var element = isArray ? type.GetElementType()! : type;
        element = Nullable.GetUnderlyingType(element) ?? element;

        List<string>? valid = null;
        double? min = null, max = null;
        int? minLength = null, maxLength = null;
        string? pattern = null;
        var allowEmpty = false;
        foreach (var attribute in p.Attributes)
        {
            switch (attribute)
            {
                case ValidateSetAttribute set: valid = set.ValidValues.Take(64).ToList(); break;
                case ValidateRangeAttribute range:
                    min = ToDouble(range.MinRange);
                    max = ToDouble(range.MaxRange);
                    break;
                case ValidateLengthAttribute length: minLength = length.MinLength; maxLength = length.MaxLength; break;
                case ValidatePatternAttribute regex: pattern = regex.RegexPattern; break;
                case AllowEmptyStringAttribute or AllowEmptyCollectionAttribute or AllowNullAttribute: allowEmpty = true; break;
            }
        }

        var multiple = false;
        if (valid is null && element.IsEnum)
        {
            valid = Enum.GetNames(element).Take(64).ToList();
            multiple = element.IsDefined(typeof(FlagsAttribute), false);
        }

        return new CommandFormParameter
        {
            Name = p.Name,
            Kind = KindOf(element, p.Name, valid is not null),
            Type = CommandHelpReader.FriendlyTypeName(type),
            IsArray = isArray,
            Mandatory = p.IsMandatory,
            Position = p.Position >= 0 ? p.Position : null,
            ValueFromPipeline = p.ValueFromPipeline,
            ValueFromPipelineByPropertyName = p.ValueFromPipelineByPropertyName,
            IsDynamic = p.IsDynamic,
            Aliases = p.Aliases?.ToList() ?? [],
            ValidValues = valid,
            Multiple = multiple || (isArray && valid is not null),
            Min = min,
            Max = max,
            MinLength = minLength,
            MaxLength = maxLength,
            Pattern = pattern,
            AllowEmpty = allowEmpty,
            Default = defaultText,
            Description = description,
        };
    }

    private static double? ToDouble(object? value)
    {
        try { return value is null ? null : Convert.ToDouble(value, CultureInfo.InvariantCulture); }
        catch { return null; }
    }

    internal static string KindOf(Type type, string name, bool hasValidValues)
    {
        if (type == typeof(SwitchParameter)) return FormKind.Switch;
        if (hasValidValues) return FormKind.Enum;
        if (type == typeof(bool)) return FormKind.Bool;
        if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
            || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(sbyte))
            return FormKind.Integer;
        if (type == typeof(double) || type == typeof(float) || type == typeof(decimal)) return FormKind.Number;
        if (type == typeof(DateTime) || type == typeof(DateTimeOffset)) return FormKind.DateTime;
        if (type == typeof(PSCredential)) return FormKind.Credential;
        if (type == typeof(SecureString)) return FormKind.SecureString;
        if (type == typeof(ScriptBlock)) return FormKind.ScriptBlock;
        if (typeof(IDictionary).IsAssignableFrom(type)) return FormKind.Hashtable;
        if (type == typeof(string) || type == typeof(char) || type == typeof(Uri))
            return name.EndsWith("Path", StringComparison.OrdinalIgnoreCase) || name is "Destination" or "PSPath" ? FormKind.Path : FormKind.String;
        return FormKind.Expression;
    }

    internal sealed record HelpText(
        string? Synopsis, string? Description,
        Dictionary<string, (string? Description, string? Default)> Parameters,
        List<CommandExample> Examples);

    private HelpText ReadHelp(CommandInfo info, CancellationToken ct)
    {
        var help = CommandHelpReader.InvokeBounded<PSObject>(_runspace, ps => ps
            .AddCommand("Microsoft.PowerShell.Core\\Get-Help")
            .AddParameter("Name", info is FunctionInfo || string.IsNullOrEmpty(info.ModuleName) ? info.Name : $"{info.ModuleName}\\{info.Name}")
            .AddParameter("Full")
            .AddParameter("ErrorAction", "Ignore"), HelpBudget, ct, unwrap: false).FirstOrDefault();
        return help is null ? new HelpText(null, null, new(StringComparer.OrdinalIgnoreCase), []) : ParseHelp(help, info.Name);
    }

    /// <summary>The parts of a <c>Get-Help -Full</c> object a form shows (pure; tested on built objects).</summary>
    internal static HelpText ParseHelp(PSObject help, string commandName)
    {
        var synopsis = CommandHelpReader.Clip(CommandHelpReader.Text(help.Properties["Synopsis"]?.Value));
        if (synopsis is not null && CommandHelpReader.LooksLikeSyntax(synopsis, commandName)) synopsis = null;
        var description = CommandHelpReader.Clip(CommandHelpReader.Text(help.Properties["description"]?.Value), 2000);

        var parameters = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
        if (help.Properties["parameters"]?.Value is PSObject paramsObj && paramsObj.Properties["parameter"]?.Value is { } list)
        {
            foreach (var entry in Enumerate(list))
            {
                if (entry is not PSObject p) continue;
                var name = p.Properties["name"]?.Value?.ToString();
                if (string.IsNullOrEmpty(name)) continue;
                var text = CommandHelpReader.Clip(CommandHelpReader.Text(p.Properties["description"]?.Value));
                var dflt = CommandHelpReader.Clip(CommandHelpReader.Text(p.Properties["defaultValue"]?.Value), 200);
                if (dflt is "None") dflt = null; // the generated stub's placeholder, not a default
                parameters[name] = (text, dflt);
            }
        }

        var examples = new List<CommandExample>();
        if (help.Properties["examples"]?.Value is PSObject examplesObj && examplesObj.Properties["example"]?.Value is { } exList)
        {
            foreach (var entry in Enumerate(exList))
            {
                if (entry is not PSObject e || examples.Count >= MaxExamples) continue;
                var code = CommandHelpReader.Text(e.Properties["code"]?.Value);
                if (string.IsNullOrWhiteSpace(code)) continue;
                var title = CommandHelpReader.Text(e.Properties["title"]?.Value)?.Trim('-', ' ', '\t');
                var (exampleCode, extra) = SplitExample(StripPrompt(code));
                var remarks = CommandHelpReader.Text(e.Properties["remarks"]?.Value);
                if (string.IsNullOrWhiteSpace(remarks)) remarks = extra;
                examples.Add(new CommandExample
                {
                    Title = string.IsNullOrWhiteSpace(title) ? null : CommandHelpReader.Clip(title, 200),
                    Code = CommandHelpReader.Clip(exampleCode, MaxExampleChars)!,
                    Remarks = CommandHelpReader.Clip(remarks, MaxExampleChars),
                });
            }
        }
        return new HelpText(synopsis, description, parameters, examples);
    }

    /// <summary>
    /// Comment-based help puts an example's code AND its explanation in <c>code</c> (remarks stay empty). The code is
    /// the first line, carried on while PowerShell says the input is incomplete (an open brace, a trailing pipe or
    /// backtick); the rest is the explanation.
    /// </summary>
    internal static (string Code, string? Remarks) SplitExample(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var take = 1;
        while (take < lines.Length)
        {
            var candidate = string.Join("\n", lines.Take(take));
            System.Management.Automation.Language.Parser.ParseInput(candidate, out _, out var errors);
            if (!errors.Any(er => er.IncompleteInput)) break;
            take++;
        }
        var code = string.Join("\n", lines.Take(take)).TrimEnd();
        var rest = string.Join("\n", lines.Skip(take)).Trim();
        return (code, rest.Length == 0 ? null : rest);
    }

    /// <summary>An example's code without a leading <c>PS C:\&gt;</c> prompt, so inserting it gives a runnable line.</summary>
    internal static string StripPrompt(string code)
    {
        var t = code.TrimStart();
        if (t.StartsWith("PS ", StringComparison.Ordinal))
        {
            var gt = t.IndexOf('>');
            if (gt > 0 && gt < 200) return t[(gt + 1)..].TrimStart();
        }
        return t;
    }

    private static IEnumerable<object?> Enumerate(object value)
    {
        var target = value is PSObject ps ? ps.BaseObject : value;
        if (target is IEnumerable e and not string)
        {
            foreach (var item in e) yield return item;
        }
        else
        {
            yield return value;
        }
    }
}
