using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Forms;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Forms;

/// <summary>
/// Forms read from a real runspace: a function's parameter sets, types, validation, param-block defaults and
/// comment-based help; a cmdlet's sets; dynamic parameters; and a typed line bound back to values. Integration
/// category (<c>tman testf "FullyQualifiedName~.Forms."</c>).
/// </summary>
[Trait("Category", "Integration")]
[Collection("PsRunspaceSerial")]
public class CommandFormRunspaceTests : IClassFixture<SharedPowerShellHostFixture>
{
    private readonly PowerShellHost _host;

    public CommandFormRunspaceTests(SharedPowerShellHostFixture fixture) => _host = fixture.Host;

    private const string Function = """
        function global:Invoke-FormProbe {
            <#
            .SYNOPSIS
            Probes forms.
            .PARAMETER Count
            How many times.
            .EXAMPLE
            PS C:\> Invoke-FormProbe -Name a -Count 2
            Twice.
            #>
            [CmdletBinding(DefaultParameterSetName = 'ByName')]
            param(
                [Parameter(Mandatory, Position = 0, ParameterSetName = 'ByName')][string]$Name,
                [Parameter(Mandatory, ParameterSetName = 'ById')][int]$Id,
                [ValidateRange(1, 5)][int]$Count = 3,
                [ValidateSet('Fast', 'Slow')][string]$Mode,
                [switch]$Force,
                [Parameter(ValueFromPipeline)][object]$InputObject
            )
            process { "$Name$Id x$Count" }
        }
        """;

    private async Task DefineAsync(string script) =>
        await _host.ExecuteAsync(script, _ => { }, _ => { }, _ => { }, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(2));

    [Fact]
    public async Task A_function_reads_as_tabs_typed_fields_defaults_and_help()
    {
        await DefineAsync(Function);
        var form = new CommandFormReader(_host.GetRunspace()).Read("Invoke-FormProbe");

        Assert.NotNull(form);
        Assert.Equal("Probes forms.", form!.Synopsis);
        Assert.Equal(["ByName", "ById"], form.ParameterSets.Select(s => s.Name));
        var byName = form.ParameterSets[0];
        var name = byName.Parameters.Single(p => p.Name == "Name");
        Assert.True(name.Mandatory);
        Assert.Equal(0, name.Position);
        var count = byName.Parameters.Single(p => p.Name == "Count");
        Assert.Equal(FormKind.Integer, count.Kind);
        Assert.Equal((1d, 5d), (count.Min, count.Max));
        Assert.Equal("3", count.Default);
        Assert.Equal("How many times.", count.Description);
        Assert.Equal(["Fast", "Slow"], byName.Parameters.Single(p => p.Name == "Mode").ValidValues);
        Assert.Equal(FormKind.Switch, byName.Parameters.Single(p => p.Name == "Force").Kind);
        Assert.True(byName.Parameters.Single(p => p.Name == "InputObject").ValueFromPipeline);
        Assert.True(form.HasCommonParameters);
        var example = Assert.Single(form.Examples);
        Assert.Equal("Invoke-FormProbe -Name a -Count 2", example.Code);
        Assert.Equal("Twice.", example.Remarks);
    }

    [Fact]
    public async Task The_built_line_runs_and_does_what_the_form_says()
    {
        await DefineAsync(Function);
        var form = new CommandFormReader(_host.GetRunspace()).Read("Invoke-FormProbe")!;
        var built = CommandLineBuilder.Build(form, "ByName", new Dictionary<string, JsonElement>
        {
            ["Name"] = JsonDocument.Parse("\"it's\"").RootElement,
            ["Count"] = JsonDocument.Parse("2").RootElement,
        });
        Assert.True(built.Ready);

        var output = new List<string>();
        await _host.ExecuteAsync(built.CommandLine, b => output.Add(b.Content), o => output.Add(o.DisplayName), _ => { }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromMinutes(2));
        Assert.Contains(output, o => o.Contains("it's0 x2")); // $Id is an [int]: unbound, it is 0
    }

    [Fact]
    public void A_cmdlet_has_its_sets_and_path_fields()
    {
        var form = new CommandFormReader(_host.GetRunspace()).Read("Get-ChildItem");
        Assert.NotNull(form);
        Assert.Contains(form!.ParameterSets, s => s.Name == "Items");
        Assert.Contains(form.ParameterSets, s => s.Name == "LiteralItems");
        Assert.Equal(FormKind.Path, form.ParameterSets.First(s => s.Name == "LiteralItems").Parameters.Single(p => p.Name == "LiteralPath").Kind);
        Assert.True(form.HasDynamicParameters); // provider parameters
    }

    [Fact]
    public async Task Dynamic_parameters_appear_for_the_values_that_add_them()
    {
        await DefineAsync("""
            function global:Invoke-DynProbe {
                [CmdletBinding()]
                param([Parameter(Position = 0)][string]$Kind)
                dynamicparam {
                    $d = [System.Management.Automation.RuntimeDefinedParameterDictionary]::new()
                    if ($Kind -eq 'extra') {
                        $a = [System.Collections.ObjectModel.Collection[System.Attribute]]::new()
                        $a.Add([System.Management.Automation.ParameterAttribute]::new())
                        $d.Add('Extra', [System.Management.Automation.RuntimeDefinedParameter]::new('Extra', [string], $a))
                    }
                    $d
                }
                end { }
            }
            """);
        var reader = new CommandFormReader(_host.GetRunspace());
        var plain = reader.Read("Invoke-DynProbe")!;
        Assert.True(plain.HasDynamicParameters);
        Assert.DoesNotContain(plain.ParameterSets.SelectMany(s => s.Parameters), p => p.Name == "Extra");

        var withExtra = reader.Read("Invoke-DynProbe", ["extra"])!;
        var extra = withExtra.ParameterSets.SelectMany(s => s.Parameters).First(p => p.Name == "Extra");
        Assert.True(extra.IsDynamic);
    }

    [Fact]
    public async Task A_typed_line_binds_back_to_its_values_positional_included()
    {
        await DefineAsync(Function);
        var previous = System.Management.Automation.Runspaces.Runspace.DefaultRunspace;
        System.Management.Automation.Runspaces.Runspace.DefaultRunspace = _host.GetRunspace();
        try
        {
            var parsed = CommandLineValues.Parse("Invoke-FormProbe 'web 1' -Count 4 -Force -Mode $m")!;
            Assert.Equal("Invoke-FormProbe", parsed.Command);
            Assert.Equal("web 1", parsed.Values["Name"]);
            Assert.Equal(4, parsed.Values["Count"]);
            Assert.Equal(true, parsed.Values["Force"]);
            Assert.Equal("$m", ((Dictionary<string, object?>)parsed.Values["Mode"]!)["$expr"]);

            Assert.True(CommandLineValues.Parse("$sel | Invoke-FormProbe -Name a")!.FromSelection);
        }
        finally { System.Management.Automation.Runspaces.Runspace.DefaultRunspace = previous; }
    }

    [Fact]
    public void An_unknown_command_has_no_form_and_a_native_one_has_no_parameters()
    {
        var reader = new CommandFormReader(_host.GetRunspace());
        Assert.Null(reader.Read("No-SuchCommand-xyz"));
        var native = reader.Read(OperatingSystem.IsWindows() ? "where.exe" : "ls");
        if (native is not null && native.CommandType == "Application") Assert.True(native.NoParameters);
    }
}
