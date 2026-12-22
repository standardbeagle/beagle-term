using BeagleTerm.Tests.Helpers;
using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Where the caret is in a command line (pure — the parser needs no runspace), and what the help
/// popup reads for it from a real runspace: parameter sets and types from Get-Command, synopsis and
/// parameter text from comment-based help.
/// </summary>
public class CommandHelpLocateTests
{
    [Theory]
    // On the command name: the command, nothing current.
    [InlineData("Get-ChildItem", 5, "Get-ChildItem", null, null)]
    // After the name: about to type the first positional argument.
    [InlineData("Get-ChildItem ", 14, "Get-ChildItem", null, 0)]
    // Typing a parameter name.
    [InlineData("Get-ChildItem -Rec", 18, "Get-ChildItem", "Rec", null)]
    // Giving a parameter its value.
    [InlineData("Get-ChildItem -Path ", 20, "Get-ChildItem", "Path", null)]
    [InlineData("Get-ChildItem -Path src", 23, "Get-ChildItem", "Path", null)]
    // Past the value: the next word is positional again.
    [InlineData("Get-ChildItem -Path src ", 24, "Get-ChildItem", null, 0)]
    // Bare arguments count up.
    [InlineData("Copy-Item a b", 13, "Copy-Item", null, 1)]
    // `-Name:value` holds its own argument.
    [InlineData("Get-Process -Name:pwsh ", 23, "Get-Process", null, 0)]
    // The innermost command in a pipeline wins.
    [InlineData("Get-ChildItem | Where-Object -Prop", 34, "Where-Object", "Prop", null)]
    [InlineData("Get-ChildItem -Path x | Sort-Object", 5, "Get-ChildItem", null, null)]
    public void LocateCommand_FindsTheCommandAndArgumentUnderTheCaret(
        string input, int cursor, string command, string? parameter, int? positional)
    {
        var located = CommandHelpReader.LocateCommand(input, cursor);

        Assert.NotNull(located);
        Assert.Equal(command, located.CommandName);
        Assert.Equal(parameter, located.TypedParameter);
        Assert.Equal(positional, located.PositionalIndex);
    }

    [Theory]
    [InlineData("cd", 2, true)]            // still typing the name
    [InlineData("Get-Ch", 3, true)]        // caret inside it
    [InlineData("cd ", 3, false)]          // the name is entered: on to its argument
    [InlineData("cd wo", 5, false)]
    [InlineData("Get-ChildItem -Rec", 18, false)]
    public void LocateCommand_SaysWhetherTheNameIsStillBeingTyped(string input, int cursor, bool onName)
    {
        Assert.Equal(onName, CommandHelpReader.LocateCommand(input, cursor)!.OnCommandName);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("   ", 2)]
    [InlineData("$x = 1", 6)]          // an assignment, not a command
    [InlineData("& $block ", 9)]       // a command whose name is not a literal
    [InlineData("Get-Item", 99)]       // caret out of range
    public void LocateCommand_NothingToDescribe_IsNull(string input, int cursor)
    {
        Assert.Null(CommandHelpReader.LocateCommand(input, cursor));
    }

    [Theory]
    [InlineData("Rec", "Recurse")]
    [InlineData("recurse", "Recurse")]
    [InlineData("s", "Recurse")]        // an alias
    [InlineData("P", null)]             // ambiguous: Path, Pattern
    [InlineData("Nope", null)]
    public void ResolveParameterName_FollowsPowerShellsPrefixAndAliasRule(string typed, string? expected)
    {
        var help = new CommandHelpInfo
        {
            Name = "X",
            CommandType = "Function",
            ParameterSets =
            [
                new ParameterSetHelp
                {
                    Name = "A", Syntax = "X",
                    Parameters =
                    [
                        new ParameterHelp { Name = "Path", Type = "string" },
                        new ParameterHelp { Name = "Pattern", Type = "string" },
                        new ParameterHelp { Name = "Recurse", Type = "switch", IsSwitch = true, Aliases = ["s"] },
                    ],
                },
            ],
        };

        Assert.Equal(expected, CommandHelpReader.ResolveParameterName(help, typed));
    }

    [Theory]
    [InlineData(typeof(string[]), "string[]")]
    [InlineData(typeof(int?), "int")]
    [InlineData(typeof(System.Management.Automation.SwitchParameter), "switch")]
    [InlineData(typeof(List<string>), "List[string]")]
    [InlineData(typeof(DateTime), "DateTime")]
    public void FriendlyTypeName_SpellsTypesAsPowerShellDoes(Type type, string expected)
    {
        Assert.Equal(expected, CommandHelpReader.FriendlyTypeName(type));
    }

    [Fact]
    public void LooksLikeSyntax_SpotsGeneratedStubsOnly()
    {
        Assert.True(CommandHelpReader.LooksLikeSyntax("Get-Thing [-Name <string>]", "Get-Thing"));
        Assert.True(CommandHelpReader.LooksLikeSyntax("\n Get-Thing ", "Get-Thing"));
        Assert.False(CommandHelpReader.LooksLikeSyntax("Gets a thing.", "Get-Thing"));
        Assert.False(CommandHelpReader.LooksLikeSyntax("Get-ThingElse does x", "Get-Thing"));
    }

    [Fact]
    public void Clip_BoundsText()
    {
        Assert.Null(CommandHelpReader.Clip("  "));
        var clipped = CommandHelpReader.Clip(new string('x', 2000))!;
        Assert.Equal(CommandHelpReader.MaxTextChars, clipped.Length);
        Assert.EndsWith("…", clipped);
    }
}

[Collection("PsRunspaceSerial")]
public sealed class CommandHelpReaderRunspaceTests : IDisposable
{
    private readonly Runspace _runspace;
    private readonly CommandHelpReader _reader;

    public CommandHelpReaderRunspaceTests()
    {
        _runspace = RunspaceFactory.CreateRunspace();
        _runspace.Open();
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        ps.AddScript("""
            function Invoke-Widget {
                <#
                .SYNOPSIS
                Spins a widget.
                .DESCRIPTION
                Spins the named widget at the given speed.
                .PARAMETER Name
                The widget to spin.
                .PARAMETER Speed
                How fast, in turns per second.
                #>
                [CmdletBinding(DefaultParameterSetName = 'ByName')]
                param(
                    [Parameter(Mandatory, Position = 0, ParameterSetName = 'ByName')]
                    [string]$Name,
                    [Parameter(ValueFromPipeline, ParameterSetName = 'ByObject')]
                    [object]$InputObject,
                    [ValidateSet('Slow', 'Fast')]
                    [string]$Speed = 'Slow',
                    [Alias('r')]
                    [switch]$Reverse
                )
            }
            Set-Alias -Name iw -Value Invoke-Widget
            function Plain { param($a) }
            """).Invoke();
        // What is read is under test here, not how long a user waits: at the user's 1.5 s a starved machine got no help text.
        _reader = new CommandHelpReader(_runspace) { Budget = TestTimeouts.Hang };
    }

    [Fact]
    public void AUsersRead_HoldsTheRunspaceForASecondAndAHalfAtMost() =>
        Assert.Equal(TimeSpan.FromMilliseconds(1500), new CommandHelpReader(_runspace).Budget);

    public void Dispose() => _runspace.Dispose();

    [Fact]
    public void ReadCommand_AFunction_HasItsSetsTypesAttributesAndHelpText()
    {
        var help = _reader.ReadCommand("Invoke-Widget");

        Assert.NotNull(help);
        Assert.Equal("Invoke-Widget", help.Name);
        Assert.Equal("Function", help.CommandType);
        Assert.Equal("Spins a widget.", help.Synopsis);
        Assert.Contains("given speed", help.Description);
        Assert.True(help.HasCommonParameters);

        Assert.Equal(["ByName", "ByObject"], help.ParameterSets.Select(s => s.Name).Order().ToArray());
        var byName = help.ParameterSets.Single(s => s.Name == "ByName");
        Assert.True(byName.IsDefault);
        Assert.StartsWith("Invoke-Widget ", byName.Syntax);

        // Common parameters are not listed one by one.
        Assert.DoesNotContain(byName.Parameters, p => p.Name == "Verbose");

        var name = byName.Parameters.Single(p => p.Name == "Name");
        Assert.True(name.Mandatory);
        Assert.Equal(0, name.Position);
        Assert.Equal("string", name.Type);
        Assert.Equal("The widget to spin.", name.Description);

        var speed = byName.Parameters.Single(p => p.Name == "Speed");
        Assert.Equal(["Slow", "Fast"], speed.ValidValues);

        var reverse = byName.Parameters.Single(p => p.Name == "Reverse");
        Assert.True(reverse.IsSwitch);
        Assert.Equal("switch", reverse.Type);
        Assert.Contains("r", reverse.Aliases);

        var input = help.ParameterSets.Single(s => s.Name == "ByObject").Parameters.Single(p => p.Name == "InputObject");
        Assert.True(input.ValueFromPipeline);
    }

    [Fact]
    public void ReadCommand_AnAlias_DescribesWhatItResolvesTo()
    {
        var help = _reader.ReadCommand("iw");

        Assert.NotNull(help);
        Assert.Equal("Invoke-Widget", help.Name);
        Assert.Equal("iw", help.AliasOf);
        Assert.Equal("Spins a widget.", help.Synopsis);
    }

    [Fact]
    public void ReadCommand_WithoutHelp_HasTheSchemaAndNoInventedSynopsis()
    {
        var help = _reader.ReadCommand("Plain");

        Assert.NotNull(help);
        Assert.Null(help.Synopsis);
        Assert.Contains(help.ParameterSets.SelectMany(s => s.Parameters), p => p.Name == "a");
    }

    [Fact]
    public void ReadCommand_Unknown_IsNull()
    {
        Assert.Null(_reader.ReadCommand("No-SuchCommand-" + Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public void ReadCommand_ARedefinedFunction_IsReadAgain()
    {
        Assert.NotNull(_reader.ReadCommand("Plain"));
        using (var ps = System.Management.Automation.PowerShell.Create())
        {
            ps.Runspace = _runspace;
            ps.AddScript("function Plain { param($b, $c) }").Invoke();
        }

        var help = _reader.ReadCommand("Plain");

        var names = help!.ParameterSets.SelectMany(s => s.Parameters).Select(p => p.Name).ToArray();
        Assert.Contains("b", names);
        Assert.DoesNotContain("a", names);
    }

    [Fact]
    public void Read_ResolvesTheParameterBeingTyped()
    {
        var at = _reader.Read("Invoke-Widget -Spe", 18);

        Assert.Equal("Invoke-Widget", at.Command?.Name);
        Assert.Equal("Speed", at.ActiveParameter);
        Assert.Null(at.PositionalIndex);
    }

    [Fact]
    public void Read_ASwitchBehindTheCaret_IsNotCurrent()
    {
        var at = _reader.Read("Invoke-Widget -Reverse ", 23);

        Assert.Null(at.ActiveParameter);
        Assert.Equal(0, at.PositionalIndex);
    }

    [Fact]
    public void Read_ACmdlet_HasItsParameterSets()
    {
        var at = _reader.Read("Get-ChildItem -Rec", 18);

        Assert.Equal("Get-ChildItem", at.Command?.Name);
        Assert.Equal("Cmdlet", at.Command?.CommandType);
        Assert.Equal("Recurse", at.ActiveParameter);
        var path = at.Command!.ParameterSets.SelectMany(s => s.Parameters).First(p => p.Name == "Path");
        Assert.Equal("string[]", path.Type);
    }

    private void Run(string script)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        ps.AddScript(script).Invoke();
    }

    [Theory]
    [InlineData("function Arg-Free { Write-Output $args }", "free")]
    [InlineData("function Arg-Splat { Get-Item @args }", "free")]
    [InlineData("function Arg-EmptyParam { param() $args[0] }", "free")]
    [InlineData("function Arg-None { 'hi' }", "none")]
    [InlineData("function Arg-Advanced { [CmdletBinding()] param() 'hi' }", "none")]
    // A nested block's $args are that block's, not the command's.
    [InlineData("function Arg-Nested { 1..2 | ForEach-Object { $args } }", "none")]
    [InlineData("function Arg-Declared($a) { $args }", null)]
    [InlineData("function Arg-Block { param($a) }", null)]
    public void ReadCommand_SaysHowAFunctionTakesArguments(string definition, string? expected)
    {
        Run(definition);
        var name = definition.Split(' ', '(')[1];

        var help = _reader.ReadCommand(name)!;

        Assert.Equal(expected, help.Arguments);
    }

    [Fact]
    public void ReadCommand_ANativeProgram_IsNativeWithItsPath()
    {
        var help = _reader.ReadCommand("dotnet");

        Assert.NotNull(help);
        Assert.Equal("native", help.Arguments);
        Assert.False(string.IsNullOrEmpty(help.Path));
    }

    [Fact]
    public void ReadCommand_ADynamicModule_IsNeverNamed()
    {
        Run("New-Module -ScriptBlock { function Get-DynProbe { $args } } | Import-Module");

        var help = _reader.ReadCommand("Get-DynProbe")!;

        Assert.Null(help.Module);
        Assert.DoesNotContain("__DynamicModule_", help.Source ?? "");
        Assert.Equal("free", help.Arguments);
    }

    [Fact]
    public void ReadCommand_AFunctionFromAProfileFile_SaysProfile_AndFromAnyOtherFile_ItsPath()
    {
        var dir = Directory.CreateTempSubdirectory("bt-cmd-origin-");
        try
        {
            var profile = Path.Combine(dir.FullName, "Microsoft.PowerShell_profile.ps1");
            File.WriteAllText(profile, "New-Module -ScriptBlock { function Get-ProfileProbe { $args } } | Import-Module");
            var other = Path.Combine(dir.FullName, "tools.ps1");
            File.WriteAllText(other, "function global:Get-FileProbe { param([string]$Name) }");
            Run($". '{profile}'; . '{other}'");

            var fromProfile = _reader.ReadCommand("Get-ProfileProbe")!;
            Assert.Equal("profile", fromProfile.Source);
            Assert.Equal(Path.GetFileName(profile), Path.GetFileName(fromProfile.SourcePath));
            Assert.Null(fromProfile.Module);

            var fromFile = _reader.ReadCommand("Get-FileProbe")!;
            Assert.EndsWith("tools.ps1", fromFile.Source);
            Assert.Equal("tools.ps1", Path.GetFileName(fromFile.SourcePath));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void ReadCommand_AFunctionThePsBashRcDefined_SaysProfile_UntilItIsRedefined()
    {
        const string rc = "function cdsp-probe { $args }";
        Run(rc);
        CommandOrigin.RecordProfileFunctions(_runspace, "/home/u/.psbashrc", rc);

        var help = _reader.ReadCommand("cdsp-probe")!;
        Assert.Equal("profile", help.Source);
        Assert.Equal("/home/u/.psbashrc", help.SourcePath);

        Run("function cdsp-probe { 'mine now' }");
        Assert.Null(_reader.ReadCommand("cdsp-probe")!.Source);
    }

    [Fact]
    public void ReadCommand_ACmdlet_NamesItsModule()
    {
        var help = _reader.ReadCommand("Get-ChildItem")!;
        Assert.Equal("Microsoft.PowerShell.Management", help.Source);
        Assert.Null(help.Arguments);
    }

    [Fact]
    public void Read_NoCommand_IsEmpty()
    {
        var at = _reader.Read("$x = 1", 6);
        Assert.Null(at.Command);
    }
}
