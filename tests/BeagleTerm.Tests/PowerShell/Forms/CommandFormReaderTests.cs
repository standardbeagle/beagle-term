using System.Management.Automation;
using System.Security;
using BeagleTerm.PowerShell.Forms;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Forms;

/// <summary>The pure parts of reading a form: the control a type needs, help text and examples, prompts stripped.</summary>
public class CommandFormReaderTests
{
    [Theory]
    [InlineData(typeof(SwitchParameter), "X", FormKind.Switch)]
    [InlineData(typeof(bool), "X", FormKind.Bool)]
    [InlineData(typeof(int), "X", FormKind.Integer)]
    [InlineData(typeof(long), "X", FormKind.Integer)]
    [InlineData(typeof(double), "X", FormKind.Number)]
    [InlineData(typeof(DateTime), "X", FormKind.DateTime)]
    [InlineData(typeof(string), "Name", FormKind.String)]
    [InlineData(typeof(string), "LiteralPath", FormKind.Path)]
    [InlineData(typeof(PSCredential), "X", FormKind.Credential)]
    [InlineData(typeof(SecureString), "X", FormKind.SecureString)]
    [InlineData(typeof(ScriptBlock), "X", FormKind.ScriptBlock)]
    [InlineData(typeof(System.Collections.Hashtable), "X", FormKind.Hashtable)]
    [InlineData(typeof(PSObject), "X", FormKind.Expression)]
    public void Each_type_gets_its_control(Type type, string name, string kind) =>
        Assert.Equal(kind, CommandFormReader.KindOf(type, name, hasValidValues: false));

    [Fact]
    public void A_set_of_valid_values_is_an_enum_whatever_the_type() =>
        Assert.Equal(FormKind.Enum, CommandFormReader.KindOf(typeof(string), "Mode", hasValidValues: true));

    [Theory]
    [InlineData("PS C:\\> Get-Item .", "Get-Item .")]
    [InlineData("PS /home/me> ls", "ls")]
    [InlineData("Get-Item .", "Get-Item .")]
    public void Example_prompts_are_stripped(string code, string expected) =>
        Assert.Equal(expected, CommandFormReader.StripPrompt(code));

    [Fact]
    public void Help_gives_synopsis_parameter_text_defaults_and_examples()
    {
        PSObject Obj(params (string, object?)[] props)
        {
            var o = new PSObject();
            foreach (var (k, v) in props) o.Properties.Add(new PSNoteProperty(k, v));
            return o;
        }

        var help = Obj(
            ("Synopsis", "Does a thing."),
            ("description", new object[] { Obj(("Text", "Longer words.")) }),
            ("parameters", Obj(("parameter", new object[]
            {
                Obj(("name", "Count"), ("description", new object[] { Obj(("Text", "How many.")) }), ("defaultValue", "10")),
                Obj(("name", "Path"), ("defaultValue", "None")),
            }))),
            ("examples", Obj(("example", new object[]
            {
                Obj(("title", "-------------------------- Example 1 --------------------------"), ("code", "PS C:\\> Do-Thing -Count 3"),
                    ("remarks", new object[] { Obj(("Text", "Three times.")) })),
                Obj(("title", "Empty"), ("code", "")),
            }))));

        var parsed = CommandFormReader.ParseHelp(help, "Do-Thing");
        Assert.Equal("Does a thing.", parsed.Synopsis);
        Assert.Equal("Longer words.", parsed.Description);
        Assert.Equal(("How many.", "10"), parsed.Parameters["count"]);
        Assert.Null(parsed.Parameters["Path"].Default);
        var ex = Assert.Single(parsed.Examples);
        Assert.Equal("Example 1", ex.Title);
        Assert.Equal("Do-Thing -Count 3", ex.Code);
        Assert.Equal("Three times.", ex.Remarks);
    }

    [Fact]
    public void A_generated_stub_synopsis_that_is_only_the_syntax_is_dropped()
    {
        var help = new PSObject();
        help.Properties.Add(new PSNoteProperty("Synopsis", "Do-Thing [-Count <int>]"));
        Assert.Null(CommandFormReader.ParseHelp(help, "Do-Thing").Synopsis);
    }

    [Theory]
    [InlineData("Get-Item x\nGets x.", "Get-Item x", "Gets x.")]
    [InlineData("Get-Item x", "Get-Item x", null)]
    [InlineData("Get-ChildItem |\n  Where-Object Length -gt 1\nBig files.", "Get-ChildItem |\n  Where-Object Length -gt 1", "Big files.")]
    [InlineData("1..3 | ForEach-Object {\n  $_\n}\n\nNumbers.", "1..3 | ForEach-Object {\n  $_\n}", "Numbers.")]
    public void An_example_splits_into_its_code_and_its_explanation(string text, string code, string? rest)
    {
        var (c, r) = CommandFormReader.SplitExample(text);
        Assert.Equal(code, c);
        Assert.Equal(rest, r);
    }
}
