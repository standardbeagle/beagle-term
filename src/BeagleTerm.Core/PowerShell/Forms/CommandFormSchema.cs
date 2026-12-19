namespace BeagleTerm.PowerShell.Forms;

/// <summary>
/// A command as a form: every parameter set (a tab), every parameter with the control it needs, what it accepts,
/// its default and its help, and the command's examples. Read from what PowerShell itself knows — <c>Get-Command</c>
/// for the schema, the function's own <c>param()</c> block for defaults, <c>Get-Help</c> (installed or comment-based)
/// for text — by <see cref="CommandFormReader"/>; turned back into a command line by <see cref="CommandLineBuilder"/>.
/// </summary>
public sealed class CommandFormSchema
{
    public required string Name { get; init; }
    public required string CommandType { get; init; }
    /// <summary>The module, when it is one a user can recognise (never PowerShell's internal <c>__DynamicModule_…</c>).</summary>
    public string? Module { get; init; }
    /// <summary>Where it comes from: <c>profile</c>, a module name, or a file path (<see cref="CommandOrigin.SourceOf"/>).</summary>
    public string? Source { get; init; }
    public string? SourcePath { get; init; }
    /// <summary>
    /// How it takes arguments when its parameters do not say (<see cref="ArgumentStyle"/>): <c>free</c> and
    /// <c>native</c> take free text after the name, which the form gives a field of its own
    /// (<see cref="CommandLineBuilder.ArgumentsKey"/>).
    /// </summary>
    public string? Arguments { get; init; }
    /// <summary>For a native program: the executable it resolves to.</summary>
    public string? Path { get; init; }
    public string? Synopsis { get; init; }
    public string? Description { get; init; }
    public List<CommandFormSet> ParameterSets { get; init; } = [];
    public List<CommandExample> Examples { get; init; } = [];
    public bool HasCommonParameters { get; init; }
    /// <summary>The command adds parameters depending on others (a provider path, a <c>DynamicParam</c> block): re-read as values change.</summary>
    public bool HasDynamicParameters { get; init; }
    /// <summary>A native program or something else with no PowerShell parameters to show.</summary>
    public bool NoParameters { get; init; }
}

public sealed class CommandFormSet
{
    public required string Name { get; init; }
    public bool IsDefault { get; init; }
    public List<CommandFormParameter> Parameters { get; init; } = [];
}

/// <summary>The control a parameter needs.</summary>
public static class FormKind
{
    public const string Switch = "switch";
    public const string Bool = "bool";
    public const string Integer = "integer";
    public const string Number = "number";
    public const string Enum = "enum";
    public const string String = "string";
    public const string Path = "path";
    public const string DateTime = "datetime";
    public const string Credential = "credential";
    public const string SecureString = "securestring";
    public const string ScriptBlock = "scriptblock";
    public const string Hashtable = "hashtable";
    /// <summary>Anything else: typed as a PowerShell expression (<c>$x</c>, <c>(Get-Item .)</c>).</summary>
    public const string Expression = "expression";
}

public sealed class CommandFormParameter
{
    public required string Name { get; init; }
    /// <summary>One of <see cref="FormKind"/>; for an array, the kind of each element.</summary>
    public required string Kind { get; init; }
    /// <summary>PowerShell's spelling of the type (<c>string[]</c>, <c>int</c>).</summary>
    public required string Type { get; init; }
    public bool IsArray { get; init; }
    public bool Mandatory { get; init; }
    public int? Position { get; init; }
    public bool ValueFromPipeline { get; init; }
    public bool ValueFromPipelineByPropertyName { get; init; }
    public bool IsDynamic { get; init; }
    public List<string> Aliases { get; init; } = [];
    public List<string>? ValidValues { get; init; }
    /// <summary>A <c>[Flags]</c> enum: several values may be chosen.</summary>
    public bool Multiple { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }
    public string? Pattern { get; init; }
    public bool AllowEmpty { get; init; }
    /// <summary>The default as written in the command (<c>param($Count = 10)</c>) or its help; display only, never sent.</summary>
    public string? Default { get; init; }
    public string? Description { get; init; }
}

public sealed class CommandExample
{
    public string? Title { get; init; }
    public required string Code { get; init; }
    public string? Remarks { get; init; }
}
