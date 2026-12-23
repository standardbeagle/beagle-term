using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.PowerShell;

/// <summary>What the command bar's help popup shows for the command under the caret.</summary>
public sealed class CommandHelpAtCursor
{
    public CommandHelpInfo? Command { get; init; }

    /// <summary>The canonical name of the parameter being typed or given a value, when one is.</summary>
    public string? ActiveParameter { get; init; }

    /// <summary>
    /// Zero-based index of the positional argument under the caret, when the caret is on (or about
    /// to type) a bare argument rather than a named parameter or its value.
    /// </summary>
    public int? PositionalIndex { get; init; }

    /// <summary>
    /// The caret is on the command's name, so the command is still being chosen: the popup says what it is. Past
    /// the name the command has been entered, and the popup is about the argument being typed instead.
    /// </summary>
    public bool OnCommandName { get; init; }
}

/// <summary>A command's schema (parameter sets, types, attributes) and its help text.</summary>
public sealed class CommandHelpInfo
{
    public required string Name { get; init; }
    public required string CommandType { get; init; }
    /// <summary>The module, when it is one a user can recognise (never PowerShell's internal <c>__DynamicModule_…</c>).</summary>
    public string? Module { get; init; }
    /// <summary>Where it comes from, to show: <c>profile</c>, a module name, or a file path (<see cref="CommandOrigin.SourceOf"/>).</summary>
    public string? Source { get; init; }
    /// <summary>The full path behind <see cref="Source"/>, when there is one.</summary>
    public string? SourcePath { get; init; }
    /// <summary>
    /// How it takes arguments when its parameters do not say: <c>free</c> (reads <c>$args</c>), <c>none</c>, or
    /// <c>native</c> (<see cref="ArgumentStyle"/>). Null when it declares parameters.
    /// </summary>
    public string? Arguments { get; init; }
    /// <summary>The alias that was typed, when <see cref="Name"/> is what it resolved to.</summary>
    public string? AliasOf { get; init; }
    public string? Synopsis { get; init; }
    public string? Description { get; init; }
    /// <summary>For an application: the executable it resolves to.</summary>
    public string? Path { get; init; }
    public List<ParameterSetHelp> ParameterSets { get; init; } = [];
    public bool HasCommonParameters { get; init; }
}

public sealed class ParameterSetHelp
{
    public required string Name { get; init; }
    public bool IsDefault { get; init; }
    public required string Syntax { get; init; }
    public List<ParameterHelp> Parameters { get; init; } = [];
}

public sealed class ParameterHelp
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public bool Mandatory { get; init; }
    public int? Position { get; init; }
    public bool ValueFromPipeline { get; init; }
    public bool IsSwitch { get; init; }
    public List<string> Aliases { get; init; } = [];
    public List<string>? ValidValues { get; init; }
    public string? Description { get; init; }
}

/// <summary>
/// Reads, for the command under the caret, what PowerShell itself knows about it: the parameter
/// sets and their types from <c>Get-Command</c> (the schema — always there) and the synopsis and
/// per-parameter descriptions from <c>Get-Help</c> (present only where help is installed or a
/// function carries comment-based help).
///
/// <para>
/// Must run under the session's exec gate (<c>SessionManagerInstance.WithRunspace</c>): every read
/// here is a pipeline on the session's one runspace. Each pipeline is bounded — a first
/// <c>Get-Command</c> may autoload a module and a first <c>Get-Help</c> loads the help system, and
/// holding the gate for that long would stall the user's next command behind a popup. A pipeline
/// that overruns is stopped; the schema without help, or nothing, is the answer.
/// </para>
/// </summary>
public sealed class CommandHelpReader
{
    internal const int MaxParameterSets = 16;
    internal const int MaxParametersPerSet = 64;
    internal const int MaxValidValues = 32;
    internal const int MaxTextChars = 600;
    private const int MaxCacheEntries = 64;

    internal static readonly TimeSpan DefaultBudget = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long one pipeline may hold the runspace. A test of what is read sets a longer one than a user would wait.</summary>
    internal TimeSpan Budget { get; init; } = DefaultBudget;

    // The parameters every advanced command has. Listing them in every set is noise; the syntax
    // line keeps its "[<CommonParameters>]" marker instead.
    private static readonly HashSet<string> CommonParameterNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Verbose", "Debug", "ErrorAction", "WarningAction", "InformationAction", "ProgressAction",
        "ErrorVariable", "WarningVariable", "InformationVariable", "OutVariable", "OutBuffer",
        "PipelineVariable", "WhatIf", "Confirm",
    };

    private readonly Runspace _runspace;

    // Help is stable for a given definition, and Get-Help is the slow half. Keyed by what the
    // command IS (module + version, or a function's script text), so a redefined function or an
    // upgraded module is read again rather than served stale.
    private readonly Dictionary<string, CommandHelpInfo> _cache = new(StringComparer.Ordinal);
    private readonly Queue<string> _cacheOrder = new();

    public CommandHelpReader(Runspace runspace)
    {
        _runspace = runspace ?? throw new ArgumentNullException(nameof(runspace));
    }

    /// <summary>Help for the command under the caret, or an empty answer when there is none.</summary>
    public CommandHelpAtCursor Read(string input, int cursorPosition, CancellationToken cancellationToken = default)
    {
        var located = LocateCommand(input, cursorPosition);
        if (located is null) return new CommandHelpAtCursor();

        var help = ReadCommand(located.CommandName, cancellationToken);
        if (help is null) return new CommandHelpAtCursor();

        string? active = null;
        if (located.TypedParameter is not null)
        {
            active = ResolveParameterName(help, located.TypedParameter);
            // A switch takes no value: once the caret has moved past it, the next word is not its.
            if (active is not null && !located.CaretInParameter && IsSwitch(help, active)) active = null;
        }

        return new CommandHelpAtCursor
        {
            Command = help,
            ActiveParameter = active,
            PositionalIndex = active is not null ? null : located.PositionalIndex ?? located.NextPositional,
            OnCommandName = located.OnCommandName,
        };
    }

    /// <param name="NextPositional">
    /// The positional index the caret would be on if <paramref name="TypedParameter"/> turns out not to
    /// take the word (a switch): only the schema can tell, so <see cref="Read"/> decides.
    /// </param>
    internal sealed record LocatedCommand(
        string CommandName, string? TypedParameter, bool CaretInParameter, int? PositionalIndex,
        int? NextPositional = null, bool OnCommandName = false);

    /// <summary>
    /// The innermost command whose extent holds the caret, the parameter the caret is typing or
    /// giving a value to, and otherwise which bare argument it is on. Pure: the parser needs no
    /// runspace.
    /// </summary>
    internal static LocatedCommand? LocateCommand(string input, int cursorPosition)
    {
        if (string.IsNullOrWhiteSpace(input) || cursorPosition < 0 || cursorPosition > input.Length) return null;

        var ast = Parser.ParseInput(input, out _, out _);
        // A command's extent ends at its last word, so `Get-Item ^` (caret after a space, about to
        // type an argument) is outside it; whitespace alone between them still counts as inside.
        // A `|` or `;` does not: `Get-Item | ^` starts the next command, which is not typed yet.
        var command = ast.FindAll(a => a is CommandAst c
                && c.Extent.StartOffset <= cursorPosition
                && (cursorPosition <= c.Extent.EndOffset
                    || string.IsNullOrWhiteSpace(input[c.Extent.EndOffset..cursorPosition])), true)
            .Cast<CommandAst>()
            .OrderByDescending(c => c.Extent.StartOffset)
            .FirstOrDefault();

        if (command is null) return null;
        if (command.CommandElements.Count == 0
            || command.CommandElements[0] is not StringConstantExpressionAst nameAst) return null;
        var name = nameAst.Value;
        if (string.IsNullOrWhiteSpace(name)) return null;

        string? typedParameter = null;
        var caretInParameter = false;
        var positional = 0;
        int? positionalIndex = null;

        for (var i = 1; i < command.CommandElements.Count; i++)
        {
            var element = command.CommandElements[i];
            if (element.Extent.StartOffset > cursorPosition) break;

            if (element is CommandParameterAst parameter)
            {
                typedParameter = parameter.ParameterName;
                caretInParameter = cursorPosition <= parameter.Extent.EndOffset;
                positionalIndex = null;
                // `-Path:value` carries its argument inside the parameter's own extent.
                if (parameter.Argument is not null && cursorPosition > parameter.Argument.Extent.EndOffset)
                    typedParameter = null;
                continue;
            }

            var holdsCaret = cursorPosition <= element.Extent.EndOffset;
            if (typedParameter is not null && !caretInParameter && PreviousIs(command, i, typedParameter))
            {
                // The value of the parameter just before it. Past its end, the caret is on the next word.
                if (holdsCaret) continue;
                typedParameter = null;
                continue;
            }

            typedParameter = null;
            if (holdsCaret)
            {
                positionalIndex = positional;
                break;
            }
            positional++;
        }

        // Caret past every element: about to type the next word.
        var last = command.CommandElements[^1];
        if (cursorPosition > last.Extent.EndOffset)
        {
            if (typedParameter is not null)
            {
                caretInParameter = false;
            }
            else if (positionalIndex is null)
            {
                positionalIndex = positional;
            }
        }

        if (cursorPosition <= nameAst.Extent.EndOffset)
        {
            // On the command name itself: describe it, but no argument is current.
            return new LocatedCommand(name, null, false, null, OnCommandName: true);
        }

        return new LocatedCommand(name, typedParameter, caretInParameter,
            typedParameter is null ? positionalIndex : null,
            typedParameter is not null && !caretInParameter ? positional : null);
    }

    private static bool PreviousIs(CommandAst command, int index, string parameterName)
        => command.CommandElements[index - 1] is CommandParameterAst p
            && p.Argument is null
            && string.Equals(p.ParameterName, parameterName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The canonical parameter a typed name means: an exact name or alias, else the one parameter
    /// it is a prefix of (PowerShell's own rule). Ambiguous or unknown is null.
    /// </summary>
    internal static string? ResolveParameterName(CommandHelpInfo help, string typed)
    {
        if (string.IsNullOrEmpty(typed)) return null;
        var all = help.ParameterSets.SelectMany(s => s.Parameters)
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var exact = all.FirstOrDefault(p => string.Equals(p.Name, typed, StringComparison.OrdinalIgnoreCase)
            || p.Aliases.Any(a => string.Equals(a, typed, StringComparison.OrdinalIgnoreCase)));
        if (exact is not null) return exact.Name;

        var prefixed = all.Where(p => p.Name.StartsWith(typed, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return prefixed.Count == 1 ? prefixed[0].Name : null;
    }

    private static bool IsSwitch(CommandHelpInfo help, string name)
        => help.ParameterSets.SelectMany(s => s.Parameters)
            .Any(p => p.IsSwitch && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The schema and help of one command, or null when the runspace does not know it.</summary>
    public CommandHelpInfo? ReadCommand(string name, CancellationToken cancellationToken = default)
    {
        var info = Invoke<CommandInfo>(ps => ps
            .AddCommand("Microsoft.PowerShell.Core\\Get-Command")
            .AddParameter("Name", name)
            .AddParameter("ErrorAction", "Ignore"), Budget, cancellationToken).FirstOrDefault();
        if (info is null) return null;

        string? aliasOf = null;
        if (info is AliasInfo alias)
        {
            aliasOf = alias.Name;
            info = alias.ResolvedCommand ?? alias.ReferencedCommand;
            if (info is null) return null;
        }

        var key = CacheKey(info);
        if (key is not null && _cache.TryGetValue(key, out var cached))
            return aliasOf is null ? cached : WithAlias(cached, aliasOf);

        var help = Build(info, aliasOf: null, cancellationToken);
        if (key is not null) Remember(key, help);
        return aliasOf is null ? help : WithAlias(help, aliasOf);
    }

    private static CommandHelpInfo WithAlias(CommandHelpInfo help, string aliasOf) => new()
    {
        Name = help.Name,
        CommandType = help.CommandType,
        Module = help.Module,
        Source = help.Source,
        SourcePath = help.SourcePath,
        Arguments = help.Arguments,
        AliasOf = aliasOf,
        Synopsis = help.Synopsis,
        Description = help.Description,
        Path = help.Path,
        ParameterSets = help.ParameterSets,
        HasCommonParameters = help.HasCommonParameters,
    };

    private void Remember(string key, CommandHelpInfo help)
    {
        if (_cache.ContainsKey(key)) return;
        _cache[key] = help;
        _cacheOrder.Enqueue(key);
        while (_cacheOrder.Count > MaxCacheEntries) _cache.Remove(_cacheOrder.Dequeue());
    }

    private static string? CacheKey(CommandInfo info)
    {
        switch (info)
        {
            case FunctionInfo function:
                // A function is redefined by assignment; its text is its identity.
                var text = function.ScriptBlock?.ToString() ?? function.Definition ?? "";
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 8);
                return $"fn|{function.Name}|{digest}";
            case CmdletInfo cmdlet:
                return $"cmdlet|{cmdlet.ModuleName}|{cmdlet.Module?.Version}|{cmdlet.Name}";
            default:
                // Applications and scripts change on disk underneath us; they are cheap anyway.
                return null;
        }
    }

    private CommandHelpInfo Build(CommandInfo info, string? aliasOf, CancellationToken cancellationToken)
    {
        if (info is ApplicationInfo application)
        {
            return new CommandHelpInfo
            {
                Name = application.Name,
                CommandType = application.CommandType.ToString(),
                AliasOf = aliasOf,
                Path = application.Path,
                Arguments = ArgumentStyle.Native,
            };
        }

        var sets = new List<ParameterSetHelp>();
        var hasCommon = false;
        IReadOnlyCollection<CommandParameterSetInfo> parameterSets;
        try { parameterSets = info.ParameterSets; }
        catch (Exception) { parameterSets = []; } // dynamic-parameter probes can throw; the schema is best effort

        foreach (var set in parameterSets.Take(MaxParameterSets))
        {
            var parameters = new List<ParameterHelp>();
            foreach (var p in set.Parameters)
            {
                if (CommonParameterNames.Contains(p.Name)) { hasCommon = true; continue; }
                if (parameters.Count >= MaxParametersPerSet) break;
                parameters.Add(new ParameterHelp
                {
                    Name = p.Name,
                    Type = FriendlyTypeName(p.ParameterType),
                    Mandatory = p.IsMandatory,
                    Position = p.Position >= 0 ? p.Position : null,
                    ValueFromPipeline = p.ValueFromPipeline || p.ValueFromPipelineByPropertyName,
                    IsSwitch = p.ParameterType == typeof(SwitchParameter),
                    Aliases = p.Aliases?.ToList() ?? [],
                    ValidValues = ValidValuesOf(p),
                    Description = Clip(p.HelpMessage),
                });
            }
            sets.Add(new ParameterSetHelp
            {
                Name = set.Name,
                IsDefault = set.IsDefault,
                Syntax = Clip($"{info.Name} {set}".Trim(), MaxTextChars * 2)!,
                Parameters = parameters,
            });
        }

        var (synopsis, description, parameterText) = ReadHelpText(info, cancellationToken);
        if (parameterText.Count > 0)
        {
            sets = sets.Select(s => new ParameterSetHelp
            {
                Name = s.Name,
                IsDefault = s.IsDefault,
                Syntax = s.Syntax,
                Parameters = s.Parameters.Select(p => p.Description is null
                        && parameterText.TryGetValue(p.Name, out var text)
                    ? new ParameterHelp
                    {
                        Name = p.Name, Type = p.Type, Mandatory = p.Mandatory, Position = p.Position,
                        ValueFromPipeline = p.ValueFromPipeline, IsSwitch = p.IsSwitch, Aliases = p.Aliases,
                        ValidValues = p.ValidValues, Description = text,
                    }
                    : p).ToList(),
            }).ToList();
        }

        var (source, sourcePath) = CommandOrigin.SourceOf(info, _runspace);
        return new CommandHelpInfo
        {
            Name = info.Name,
            CommandType = info.CommandType.ToString(),
            Module = CommandOrigin.ModuleName(info),
            Source = source,
            SourcePath = sourcePath,
            Arguments = CommandOrigin.ArgumentStyleOf(info),
            AliasOf = aliasOf,
            Synopsis = synopsis,
            Description = description,
            ParameterSets = sets,
            HasCommonParameters = hasCommon,
        };
    }

    private (string? Synopsis, string? Description, Dictionary<string, string> Parameters) ReadHelpText(
        CommandInfo info, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var help = Invoke<PSObject>(ps => ps
            .AddCommand("Microsoft.PowerShell.Core\\Get-Help")
            .AddParameter("Name", info is FunctionInfo ? info.Name : QualifiedName(info))
            .AddParameter("ErrorAction", "Ignore"), Budget, cancellationToken, unwrap: false).FirstOrDefault();
        if (help is null) return (null, null, parameters);

        var synopsis = Clip(Text(help.Properties["Synopsis"]?.Value));
        // With no help installed, Get-Help answers with a generated stub whose "synopsis" is the
        // syntax line again. That is not a synopsis, and the popup already shows the syntax.
        if (synopsis is not null && LooksLikeSyntax(synopsis, info.Name)) synopsis = null;

        var description = Clip(Text(help.Properties["description"]?.Value));

        if (help.Properties["parameters"]?.Value is PSObject paramsObj
            && paramsObj.Properties["parameter"]?.Value is { } list)
        {
            foreach (var entry in Enumerate(list))
            {
                if (entry is not PSObject p) continue;
                var pname = p.Properties["name"]?.Value?.ToString();
                var ptext = Clip(Text(p.Properties["description"]?.Value));
                if (!string.IsNullOrEmpty(pname) && !string.IsNullOrEmpty(ptext)) parameters[pname] = ptext;
            }
        }

        return (synopsis, description, parameters);
    }

    private static string QualifiedName(CommandInfo info)
        => string.IsNullOrEmpty(info.ModuleName) ? info.Name : $"{info.ModuleName}\\{info.Name}";

    internal static bool LooksLikeSyntax(string synopsis, string commandName)
    {
        var trimmed = synopsis.TrimStart();
        if (!trimmed.StartsWith(commandName, StringComparison.OrdinalIgnoreCase)) return false;
        var rest = trimmed[commandName.Length..];
        return rest.Length == 0 || char.IsWhiteSpace(rest[0]);
    }

    /// <summary>The text of a help field: a string, or MAML's array of <c>{ Text = … }</c> paragraphs.</summary>
    internal static string? Text(object? value)
    {
        switch (value)
        {
            case null: return null;
            case string s: return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            case PSObject ps when ps.BaseObject is string bs: return Text(bs);
            case PSObject ps when ps.Properties["Text"] is { } textProp: return Text(textProp.Value);
            default:
                if (value is IEnumerable e and not string)
                {
                    var parts = Enumerate(e).Select(Text).Where(t => !string.IsNullOrEmpty(t)).ToList();
                    return parts.Count == 0 ? null : string.Join("\n", parts);
                }
                if (value is PSObject other && other.BaseObject is IEnumerable inner and not string)
                    return Text(inner);
                return Text(value.ToString());
        }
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

    internal static string? Clip(string? text, int max = MaxTextChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        return t.Length <= max ? t : string.Concat(t.AsSpan(0, max - 1), "…");
    }

    private static List<string>? ValidValuesOf(CommandParameterInfo p)
    {
        foreach (var attribute in p.Attributes)
        {
            if (attribute is ValidateSetAttribute set)
                return set.ValidValues.Take(MaxValidValues).ToList();
        }
        var type = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
        if (type.IsEnum) return Enum.GetNames(type).Take(MaxValidValues).ToList();
        return null;
    }

    /// <summary>PowerShell's spelling of a type: <c>string[]</c>, <c>int</c>, <c>switch</c>.</summary>
    internal static string FriendlyTypeName(Type type)
    {
        if (type == typeof(SwitchParameter)) return "switch";
        if (type.IsArray) return FriendlyTypeName(type.GetElementType()!) + "[]";
        var nullable = Nullable.GetUnderlyingType(type);
        if (nullable is not null) return FriendlyTypeName(nullable);
        return type switch
        {
            _ when type == typeof(string) => "string",
            _ when type == typeof(int) => "int",
            _ when type == typeof(long) => "long",
            _ when type == typeof(bool) => "bool",
            _ when type == typeof(double) => "double",
            _ when type == typeof(object) => "Object",
            _ when type == typeof(ScriptBlock) => "scriptblock",
            _ when type == typeof(Hashtable) => "hashtable",
            _ when type == typeof(PSObject) => "psobject",
            _ when type.IsGenericType => type.Name[..type.Name.IndexOf('`')] + "["
                + string.Join(",", type.GetGenericArguments().Select(FriendlyTypeName)) + "]",
            _ => type.Name,
        };
    }

    private List<T> Invoke<T>(
        Func<System.Management.Automation.PowerShell, System.Management.Automation.PowerShell> build,
        TimeSpan budget, CancellationToken cancellationToken, bool unwrap = true)
        => InvokeBounded<T>(_runspace, build, budget, cancellationToken, unwrap);

    /// <summary>
    /// One pipeline on <paramref name="runspace"/>, stopped if it overruns <paramref name="budget"/> (or is
    /// cancelled): its results of type <typeparamref name="T"/>, or none. The caller holds the exec gate.
    /// </summary>
    internal static List<T> InvokeBounded<T>(Runspace runspace,
        Func<System.Management.Automation.PowerShell, System.Management.Automation.PowerShell> build,
        TimeSpan budget, CancellationToken cancellationToken, bool unwrap = true)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = runspace;
        build(ps);
        var async = ps.BeginInvoke();
        var waited = WaitHandle.WaitAny([async.AsyncWaitHandle, cancellationToken.WaitHandle], budget);
        if (waited != 0)
        {
            try { ps.Stop(); } catch { /* already finished or never started */ }
            return [];
        }
        PSDataCollection<PSObject> results;
        try { results = ps.EndInvoke(async); }
        catch (RuntimeException) { return []; }

        var list = new List<T>();
        foreach (var r in results)
        {
            if (r is null) continue;
            object value = unwrap ? r.BaseObject : r;
            if (value is T t) list.Add(t);
        }
        return list;
    }
}
