using System.Text.Json;
using BeagleTerm.PowerShell.Forms;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Forms;

/// <summary>How each kind of form value is written into the command line, and what stops a line from being ready.</summary>
public class CommandLineBuilderTests
{
    private static CommandFormParameter P(string name, string kind, bool mandatory = false, bool array = false,
        List<string>? valid = null, double? min = null, double? max = null, bool pipeline = false, bool multiple = false,
        string? pattern = null, int? position = null) => new()
    {
        Name = name, Kind = kind, Type = kind, IsArray = array, Mandatory = mandatory, ValidValues = valid,
        Min = min, Max = max, ValueFromPipeline = pipeline, Multiple = multiple, Pattern = pattern, Position = position,
    };

    private static CommandFormSchema Schema(params CommandFormParameter[] parameters) => new()
    {
        Name = "Do-Thing", CommandType = "Function",
        ParameterSets = [new CommandFormSet { Name = "Default", IsDefault = true, Parameters = parameters.ToList() }],
    };

    private static FormBuild Build(CommandFormSchema schema, string json) =>
        CommandLineBuilder.Build(schema, null,
            JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()));

    [Fact]
    public void Strings_are_quoted_with_every_quote_doubled_and_switches_are_bare()
    {
        var b = Build(Schema(P("Path", FormKind.Path), P("Force", FormKind.Switch), P("Recurse", FormKind.Switch)),
            """{"Path":"C:\\it's here","Force":true,"Recurse":false}""");
        Assert.Equal("Do-Thing -Path 'C:\\it''s here' -Force", b.CommandLine);
        Assert.True(b.Ready);
    }

    [Fact]
    public void Positional_parameters_come_first_and_everything_is_named()
    {
        var b = Build(Schema(P("Filter", FormKind.String), P("Path", FormKind.Path, position: 0)), """{"Filter":"*.cs","Path":"src"}""");
        Assert.Equal("Do-Thing -Path 'src' -Filter '*.cs'", b.CommandLine);
    }

    [Fact]
    public void A_missing_mandatory_parameter_is_named_and_the_line_is_not_ready()
    {
        var b = Build(Schema(P("Name", FormKind.String, mandatory: true)), "{}");
        Assert.Equal(["Name"], b.Missing);
        Assert.False(b.Ready);
        Assert.Equal("Do-Thing", b.CommandLine);
    }

    [Fact]
    public void Numbers_are_checked_against_their_kind_and_range()
    {
        var schema = Schema(P("Count", FormKind.Integer, min: 1, max: 10), P("Ratio", FormKind.Number));
        Assert.Equal("Do-Thing -Count 5 -Ratio 0.25", Build(schema, """{"Count":"5","Ratio":0.25}""").CommandLine);
        Assert.Equal("Enter a whole number", Assert.Single(Build(schema, """{"Count":"1.5"}""").Problems).Message);
        Assert.Equal("At most 10", Assert.Single(Build(schema, """{"Count":11}""").Problems).Message);
        Assert.Equal("Enter a number", Assert.Single(Build(schema, """{"Ratio":"1; rm x"}""").Problems).Message);
    }

    [Fact]
    public void Enum_values_must_be_in_the_set_and_are_written_as_the_set_spells_them()
    {
        var schema = Schema(P("Mode", FormKind.Enum, valid: ["Fast", "Slow"]));
        Assert.Equal("Do-Thing -Mode 'Fast'", Build(schema, """{"Mode":"fast"}""").CommandLine);
        Assert.Contains("One of", Assert.Single(Build(schema, """{"Mode":"x'; rm"}""").Problems).Message);
    }

    [Fact]
    public void A_flags_enum_is_one_value_and_an_array_is_a_comma_list()
    {
        var schema = Schema(P("Access", FormKind.Enum, valid: ["Read", "Write"], multiple: true), P("Name", FormKind.String, array: true));
        Assert.Equal("Do-Thing -Access 'Read,Write' -Name 'a', 'b c'",
            Build(schema, """{"Access":["Read","Write"],"Name":["a","b c"]}""").CommandLine);
    }

    [Fact]
    public void Bools_use_the_colon_form()
    {
        Assert.Equal("Do-Thing -Enabled:$false", Build(Schema(P("Enabled", FormKind.Bool)), """{"Enabled":false}""").CommandLine);
    }

    [Fact]
    public void The_selection_is_piped_into_a_pipeline_parameter_only()
    {
        var schema = Schema(P("InputObject", FormKind.Expression, pipeline: true), P("Name", FormKind.String));
        var b = Build(schema, """{"InputObject":{"$sel":true},"Name":"x"}""");
        Assert.Equal("$sel | Do-Thing -Name 'x'", b.CommandLine);
        Assert.True(b.UsesSelection);
        Assert.Contains("pipeline", Assert.Single(Build(schema, """{"Name":{"$sel":true}}""").Problems).Message);
    }

    [Fact]
    public void An_expression_is_written_as_typed_and_wrapped_when_it_is_a_bare_command()
    {
        var schema = Schema(P("Path", FormKind.Path), P("Filter", FormKind.String));
        Assert.Equal("Do-Thing -Path $HOME -Filter (Get-Date -Format yyyy)",
            Build(schema, """{"Path":{"$expr":"$HOME"},"Filter":{"$expr":"Get-Date -Format yyyy"}}""").CommandLine);
    }

    [Fact]
    public void Secrets_are_asked_for_when_the_command_runs_never_written()
    {
        var schema = Schema(P("Credential", FormKind.Credential), P("Password", FormKind.SecureString));
        Assert.Equal("Do-Thing -Credential (Get-Credential -UserName 'bob') -Password (Read-Host -AsSecureString -Prompt 'Password')",
            Build(schema, """{"Credential":"bob","Password":"prompt"}""").CommandLine);
        Assert.NotEmpty(Build(schema, """{"Password":"hunter2"}""").Problems);
    }

    [Fact]
    public void Script_blocks_and_hashtables_get_their_brackets()
    {
        var schema = Schema(P("Filter", FormKind.ScriptBlock), P("Map", FormKind.Hashtable));
        Assert.Equal("Do-Thing -Filter { $_.Length -gt 1 } -Map @{ A = 1 }",
            Build(schema, """{"Filter":"$_.Length -gt 1","Map":"A = 1"}""").CommandLine);
    }

    [Fact]
    public void A_pattern_and_newlines_are_enforced_on_strings()
    {
        var schema = Schema(P("Code", FormKind.String, pattern: "^[A-Z]{3}$"));
        Assert.Equal("Do-Thing -Code 'abc'", Build(schema, """{"Code":"abc"}""").CommandLine);
        Assert.NotEmpty(Build(schema, """{"Code":"ABCD"}""").Problems);
        Assert.Equal("One line only", Assert.Single(Build(Schema(P("S", FormKind.String)), """{"S":"a\nb"}""").Problems).Message);
    }

    [Fact]
    public void Another_set_is_chosen_by_name()
    {
        var schema = new CommandFormSchema
        {
            Name = "Get-X", CommandType = "Cmdlet",
            ParameterSets =
            [
                new CommandFormSet { Name = "ByName", IsDefault = true, Parameters = [P("Name", FormKind.String)] },
                new CommandFormSet { Name = "ById", Parameters = [P("Id", FormKind.Integer)] },
            ],
        };
        var b = CommandLineBuilder.Build(schema, "ById",
            new Dictionary<string, JsonElement> { ["Id"] = JsonDocument.Parse("7").RootElement, ["Name"] = JsonDocument.Parse("\"x\"").RootElement });
        Assert.Equal("Get-X -Id 7", b.CommandLine);
    }

    [Theory]
    [InlineData("Get-ChildItem", "Get-ChildItem")]
    [InlineData("C:\\tools\\run.ps1", "C:\\tools\\run.ps1")]
    [InlineData("C:\\my tools\\run.ps1", "& 'C:\\my tools\\run.ps1'")]
    public void Command_names_are_invoked_safely(string name, string expected) =>
        Assert.Equal(expected, CommandLineBuilder.CommandName(name));

    [Theory]
    [InlineData(BeagleTerm.PowerShell.ArgumentStyle.Free)]
    [InlineData(BeagleTerm.PowerShell.ArgumentStyle.Native)]
    public void Free_text_arguments_go_after_the_name_as_typed_for_a_command_that_takes_them(string style)
    {
        var schema = new CommandFormSchema { Name = "cdsp", CommandType = "Function", Arguments = style, NoParameters = style == "native" };
        var b = Build(schema, """{"$args":"  work --fast 'a b'  "}""");
        Assert.Equal("cdsp work --fast 'a b'", b.CommandLine);
        Assert.True(b.Ready);
    }

    [Fact]
    public void Free_text_arguments_are_refused_by_a_command_that_declares_parameters_or_takes_none()
    {
        var declared = Build(Schema(P("Name", FormKind.String)), """{"$args":"x"}""");
        Assert.Equal("Do-Thing", declared.CommandLine);
        Assert.Contains(declared.Problems, p => p.Parameter == CommandLineBuilder.ArgumentsKey);
        Assert.False(declared.Ready);

        var none = Build(new CommandFormSchema { Name = "f", CommandType = "Function", Arguments = BeagleTerm.PowerShell.ArgumentStyle.None },
            """{"$args":"x"}""");
        Assert.False(none.Ready);
    }

    [Fact]
    public void Free_text_arguments_stay_on_one_line()
    {
        var schema = new CommandFormSchema { Name = "git", CommandType = "Application", Arguments = "native", NoParameters = true };
        var b = Build(schema, """{"$args":"status\nRemove-Item x"}""");
        Assert.False(b.Ready);
        Assert.Equal("git", b.CommandLine);
        Assert.True(Build(schema, """{"$args":""}""").Ready);
    }
}

/// <summary>A typed line's free text, which a form for a free-text command opens prefilled with.</summary>
public class CommandLineValuesFreeTextTests
{
    [Theory]
    [InlineData("cdsp-probe-unknown work --fast 'a b'", "work --fast 'a b'")]
    [InlineData("cdsp-probe-unknown   ", null)]
    [InlineData("cdsp-probe-unknown x | Sort-Object", "x")]
    public void The_text_after_the_name_is_kept_as_typed(string line, string? expected)
    {
        Assert.Equal(expected, CommandLineValues.Parse(line)!.ArgumentText);
    }

    [Fact]
    public void A_free_text_form_opens_with_it_and_any_other_form_does_not()
    {
        var parsed = CommandLineValues.Parse("cdsp-probe-unknown work")!;
        var free = new CommandFormSchema { Name = "cdsp", CommandType = "Function", Arguments = "free" };
        var declared = new CommandFormSchema { Name = "cdsp", CommandType = "Function" };

        Assert.Equal("work", CommandLineValues.ValuesFor(free, parsed)[CommandLineBuilder.ArgumentsKey]);
        Assert.False(CommandLineValues.ValuesFor(declared, parsed).ContainsKey(CommandLineBuilder.ArgumentsKey));
        Assert.False(CommandLineValues.ValuesFor(null, parsed).ContainsKey(CommandLineBuilder.ArgumentsKey));
    }
}
