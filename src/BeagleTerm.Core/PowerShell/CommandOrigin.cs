using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Runtime.CompilerServices;

namespace BeagleTerm.PowerShell;

/// <summary>How a command takes its arguments, when its parameters alone do not say (<see cref="CommandOrigin.ArgumentStyleOf"/>).</summary>
public static class ArgumentStyle
{
    /// <summary>Declares no parameters and reads <c>$args</c>: it takes whatever words follow it (every ps-bash function).</summary>
    public const string Free = "free";
    /// <summary>Declares no parameters and reads no <c>$args</c>: there is nothing to give it.</summary>
    public const string None = "none";
    /// <summary>A native program: its options are its own, PowerShell knows none of them.</summary>
    public const string Native = "native";

    /// <summary>Free text after the command name is how it is given arguments.</summary>
    public static bool TakesFreeText(string? style) => style is Free or Native;
}

/// <summary>
/// Where a command comes from and how it takes arguments — the one decision the command bar's help popup
/// (<see cref="CommandHelpReader"/>) and the form (<see cref="Forms.CommandFormReader"/>) both show.
///
/// <para>
/// A module named <c>__DynamicModule_&lt;guid&gt;</c> is PowerShell's internal name for a module made from a script block
/// (<c>New-Module { … }</c>, and what a profile builds that way). It names nothing a user can recognise, so it is never
/// shown: the source is then the file the definition came from (a profile is called <c>profile</c>), or the
/// <c>.psbashrc</c> the session sourced, or nothing.
/// </para>
/// </summary>
public static class CommandOrigin
{
    public const string DynamicModulePrefix = "__DynamicModule_";
    public const string ProfileSource = "profile";

    /// <summary>The functions a session's <c>.psbashrc</c> defined, by the exact text of each one's body.</summary>
    private sealed class ProfileFunctions
    {
        public required string? Path { get; init; }
        public required Dictionary<string, string> Definitions { get; init; }
    }

    private static readonly ConditionalWeakTable<Runspace, ProfileFunctions> Profiles = new();

    /// <summary>The module worth naming: null for none, or for PowerShell's internal dynamic-module name.</summary>
    public static string? ModuleName(CommandInfo info)
    {
        var name = info.ModuleName;
        if (string.IsNullOrEmpty(name) || IsDynamicModuleName(name)) return null;
        return name;
    }

    public static bool IsDynamicModuleName(string? name)
        => name is not null && name.StartsWith(DynamicModulePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Records what a session's <c>.psbashrc</c> defined (<paramref name="script"/> is the PowerShell it ran), so its
    /// functions can be named as the profile's. Only a function whose definition is still exactly that text counts:
    /// one redefined at the prompt afterwards is not the profile's any more.
    /// </summary>
    public static void RecordProfileFunctions(Runspace runspace, string? path, string script)
    {
        var definitions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var ast = Parser.ParseInput(script, out _, out _);
            foreach (var fd in ast.FindAll(a => a is FunctionDefinitionAst, true).Cast<FunctionDefinitionAst>())
                definitions[BareName(fd.Name)] = fd.Body.Extent.Text;
        }
        catch (Exception) { return; } // a script that does not parse ran nothing worth naming
        Profiles.AddOrUpdate(runspace, new ProfileFunctions { Path = path, Definitions = definitions });
    }

    private static string BareName(string name)
    {
        var colon = name.IndexOf(':');
        return colon >= 0 && colon < name.Length - 1 ? name[(colon + 1)..] : name;
    }

    /// <summary>
    /// What the command came from, as a short label (<c>profile</c>, a module name, a file path) and the full path
    /// behind it when there is one. An application's path is its own field, so it has no source label here.
    /// </summary>
    public static (string? Source, string? Path) SourceOf(CommandInfo info, Runspace? runspace)
    {
        if (info is ApplicationInfo) return (null, null);

        if (ModuleName(info) is { } module)
        {
            string? modulePath = null;
            try { modulePath = string.IsNullOrEmpty(info.Module?.Path) ? null : info.Module!.Path; }
            catch (Exception) { /* a module's path is best effort */ }
            return (module, modulePath);
        }

        var file = FileOf(info);
        if (!string.IsNullOrEmpty(file))
            return IsProfileFile(file, runspace) ? (ProfileSource, file) : (ShortPath(file), file);

        if (runspace is not null && info is FunctionInfo function
            && Profiles.TryGetValue(runspace, out var profile)
            && profile.Definitions.TryGetValue(function.Name, out var text)
            && DefinitionText(function) is { } current
            && string.Equals(current, text, StringComparison.Ordinal))
        {
            return (ProfileSource, profile.Path);
        }

        return (null, null);
    }

    private static string? FileOf(CommandInfo info)
    {
        try
        {
            return info switch
            {
                ExternalScriptInfo script => script.Path,
                FunctionInfo function => function.ScriptBlock?.File,
                _ => null,
            };
        }
        catch (Exception) { return null; }
    }

    private static string? DefinitionText(FunctionInfo function)
    {
        // The body's text: the AST is the function's definition, or its body block, depending on how it was made.
        try
        {
            return function.ScriptBlock?.Ast switch
            {
                FunctionDefinitionAst fd => fd.Body.Extent.Text,
                ScriptBlockAst sb => sb.Extent.Text,
                _ => null,
            };
        }
        catch (Exception) { return null; }
    }

    /// <summary>A PowerShell profile (any of <c>$PROFILE</c>'s four, or a file named like one) or a <c>.psbashrc</c>.</summary>
    internal static bool IsProfileFile(string file, Runspace? runspace)
    {
        var name = System.IO.Path.GetFileName(file);
        if (name.Equals(".psbashrc", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("profile.ps1", StringComparison.OrdinalIgnoreCase))
            return true;
        if (runspace is null) return false;
        try
        {
            if (runspace.SessionStateProxy.PSVariable.GetValue("PROFILE") is not { } value) return false;
            var paths = new List<string>();
            if (value is PSObject ps)
            {
                if (ps.BaseObject is string s) paths.Add(s);
                foreach (var p in ps.Properties)
                    if (p.MemberType == PSMemberTypes.NoteProperty && p.Value is string v) paths.Add(v);
            }
            else if (value is string plain) paths.Add(plain);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return paths.Any(p => string.Equals(p, file, comparison));
        }
        catch (Exception) { return false; }
    }

    /// <summary>A path under the home directory as <c>~/…</c>, which is how a user reads it.</summary>
    internal static string ShortPath(string file)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home) && file.Length > home.Length
            && file.StartsWith(home, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && (file[home.Length] == '/' || file[home.Length] == '\\'))
            return "~" + file[home.Length..];
        return file;
    }

    /// <summary>
    /// How a command takes arguments when its declared parameters do not say: <see cref="ArgumentStyle.Native"/> for a
    /// program, and for a function or script that declares no parameters <see cref="ArgumentStyle.Free"/> when its body
    /// reads <c>$args</c> (or splats <c>@args</c>), <see cref="ArgumentStyle.None"/> when it does not. Null for anything
    /// that declares parameters, or that cannot be read.
    /// </summary>
    public static string? ArgumentStyleOf(CommandInfo info)
    {
        if (info is ApplicationInfo) return ArgumentStyle.Native;

        Ast? ast;
        try
        {
            ast = info switch
            {
                FunctionInfo function => function.ScriptBlock?.Ast,
                ExternalScriptInfo script => script.ScriptBlock?.Ast,
                _ => null,
            };
        }
        catch (Exception) { return null; }

        return ast switch
        {
            FunctionDefinitionAst fd => StyleOf(fd.Body, fd.Parameters),
            ScriptBlockAst { Parent: FunctionDefinitionAst fd } sb => StyleOf(sb, fd.Parameters),
            ScriptBlockAst sb => StyleOf(sb, null),
            _ => null,
        };
    }

    private static string? StyleOf(ScriptBlockAst body, IReadOnlyCollection<ParameterAst>? definitionParameters)
    {
        if (definitionParameters is { Count: > 0 }) return null;
        if (body.ParamBlock is { } paramBlock)
        {
            if (paramBlock.Parameters.Count > 0) return null;
            if (IsAdvanced(paramBlock)) return ArgumentStyle.None;
        }
        return ReadsArgs(body) ? ArgumentStyle.Free : ArgumentStyle.None;
    }

    // [CmdletBinding()] binds every argument to a parameter, so an advanced function has no $args to read.
    private static bool IsAdvanced(ParamBlockAst paramBlock)
        => paramBlock.Attributes.Any(a => a.TypeName.Name.EndsWith("CmdletBinding", StringComparison.OrdinalIgnoreCase)
            || a.TypeName.Name.EndsWith("CmdletBindingAttribute", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The body's own <c>$args</c>: a reference inside a nested script block (<c>ForEach-Object { $args }</c>) is that
    /// block's arguments, not the command's.
    /// </summary>
    internal static bool ReadsArgs(ScriptBlockAst body)
        => body.Find(a => a is VariableExpressionAst v
                && v.VariablePath.UserPath.Equals("args", StringComparison.OrdinalIgnoreCase)
                && NearestScriptBlock(v) == body, true) is not null;

    private static ScriptBlockAst? NearestScriptBlock(Ast ast)
    {
        for (var p = ast.Parent; p is not null; p = p.Parent)
            if (p is ScriptBlockAst sb) return sb;
        return null;
    }
}
