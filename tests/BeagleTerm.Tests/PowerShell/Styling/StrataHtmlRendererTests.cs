using System.Management.Automation;
using BeagleTerm.PowerShell.Styling;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Styling;

/// <summary>A row type; top level, so its Strata kind is plainly <c>Svc</c>.</summary>
public sealed class Svc
{
    public string Name { get; init; } = "";
    public string Status { get; init; } = "";
    public int Cpu { get; init; }
}

/// <summary>
/// The Strata HTML projection: selectors over the object tree (type, attributes, cells), a closed set of styles
/// written from typed values, everything encoded, and the stylesheet's diagnostics with line and column.
/// </summary>
public class StrataHtmlRendererTests
{
    private static List<PSObject> Rows(params Svc[] svcs) => svcs.Select(s => new PSObject(s)).ToList();

    private static readonly string[] Columns = ["Name", "Status", "Cpu"];

    private static StyledRender Render(string css, params Svc[] svcs) =>
        StrataHtmlRenderer.Render(Rows(svcs), Columns, ObjectStylesheet.Parse(css));

    [Fact]
    public void Without_rules_it_is_a_plain_table_of_the_shown_columns()
    {
        var r = Render("", new Svc { Name = "api", Status = "Running", Cpu = 3 });

        Assert.Equal(1, r.Rows);
        Assert.False(r.Truncated);
        Assert.Contains("<th>Name</th><th>Status</th><th>Cpu</th>", r.Html);
        Assert.Contains("<tr><td>api</td><td>Running</td><td>3</td></tr>", r.Html);
        Assert.DoesNotContain("style=", r.Html);
    }

    [Fact]
    public void A_rule_on_the_type_with_an_attribute_selector_styles_only_matching_rows()
    {
        var r = Render("Svc[Status=\"Stopped\"] { color: #ff0000; font-weight: bold; }",
            new Svc { Name = "a", Status = "Running" }, new Svc { Name = "b", Status = "Stopped" });

        Assert.Contains("<tr><td>a</td>", r.Html);
        Assert.Contains("<tr style=\"color:#ff0000;font-weight:700;\">", r.Html);
    }

    [Fact]
    public void Numeric_attribute_comparisons_and_cell_classes_reach_one_cell()
    {
        var r = Render("Svc[Cpu > 50] Cell.Cpu { text-align: right; background: yellow; }",
            new Svc { Name = "hot", Cpu = 90 }, new Svc { Name = "cold", Cpu = 1 });

        Assert.Contains("<td style=\"background:var(--ansi-yellow);text-align:right;\">90</td>", r.Html);
        Assert.Contains("<td>1</td>", r.Html);
    }

    [Fact]
    public void Ansi_color_names_follow_the_theme_and_rgb_is_written_from_the_parsed_value()
    {
        var r = Render("Cell:first-child { color: brightcyan; } Cell.Status { color: rgb(10 20 30 / 50%); }",
            new Svc { Name = "x", Status = "y" });

        Assert.Contains("color:var(--ansi-bright-cyan)", r.Html);
        Assert.Contains("color:rgba(10,20,30,0.5", r.Html);
    }

    [Fact]
    public void Display_none_hides_a_row_and_a_cell()
    {
        var r = Render("Svc[Name=\"secret\"] { display: none; } Cell.Cpu { display: none; }",
            new Svc { Name = "secret" }, new Svc { Name = "shown" });

        Assert.DoesNotContain(">secret<", r.Html);
        Assert.Contains("<td hidden>0</td>", r.Html);
    }

    [Fact]
    public void Text_from_objects_and_column_names_is_encoded_never_markup()
    {
        var rows = new List<PSObject> { new(new Svc { Name = "<img src=x onerror=alert(1)>", Status = "\"&'" }) };
        var r = StrataHtmlRenderer.Render(rows, ["Name", "Status", "<b>"], ObjectStylesheet.Empty);

        Assert.DoesNotContain("<img", r.Html);
        Assert.DoesNotContain("<b>", r.Html);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", r.Html);
        Assert.Contains("&quot;&amp;&#39;", r.Html);
    }

    [Fact]
    public void A_stylesheet_cannot_smuggle_a_style_the_projection_did_not_write()
    {
        var r = Render("Svc { color: red; background: url(javascript:alert(1)); behavior: x; } Svc { font-family: \"};x\" }",
            new Svc { Name = "a" });

        Assert.DoesNotContain("url(", r.Html);
        Assert.DoesNotContain("javascript", r.Html);
        Assert.DoesNotContain("behavior", r.Html);
        Assert.DoesNotContain("font-family", r.Html);
        Assert.Contains("color:var(--ansi-red)", r.Html);
    }

    [Fact]
    public void Diagnostics_carry_line_and_column_and_the_rest_still_applies()
    {
        var sheet = ObjectStylesheet.Parse("Svc { color: red; }\nSvc { colr: blue; }\n");

        var d = Assert.Single(sheet.Diagnostics);
        Assert.Equal(2, d.Line);
        Assert.True(d.Column >= 1);
        Assert.Contains("colr", d.Message);
        Assert.Contains("color:var(--ansi-red)", StrataHtmlRenderer.Render(Rows(new Svc { Name = "a" }), Columns, sheet).Html);
    }

    [Fact]
    public void A_stylesheet_past_the_limit_is_refused_with_a_diagnostic()
    {
        var sheet = ObjectStylesheet.Parse(new string(' ', ObjectStylesheet.MaxChars + 1));
        Assert.Equal("error", Assert.Single(sheet.Diagnostics).Severity);
    }

    [Fact]
    public void Parsed_sheets_are_reused_for_the_same_text()
    {
        Assert.Same(ObjectStylesheet.Parse("Svc { color: red; }"), ObjectStylesheet.Parse("Svc { color: red; }"));
    }

    [Fact]
    public void Rows_past_the_cap_are_cut_and_said_to_be()
    {
        var rows = Enumerable.Range(0, StrataHtmlRenderer.MaxRows + 5).Select(i => new PSObject(new Svc { Name = $"n{i}" })).ToList();
        var r = StrataHtmlRenderer.Render(rows, ["Name"], ObjectStylesheet.Empty);
        Assert.True(r.Truncated);
        Assert.Equal(StrataHtmlRenderer.MaxRows, r.Rows);
    }

    [Fact]
    public void Redaction_applies_to_every_cell()
    {
        var r = StrataHtmlRenderer.Render(Rows(new Svc { Name = "token-123" }), ["Name"], ObjectStylesheet.Empty,
            s => s.Replace("token-123", "***"));
        Assert.DoesNotContain("token-123", r.Html);
        Assert.Contains("<td>***</td>", r.Html);
    }

    [Fact]
    public void Scalars_render_as_one_Value_column()
    {
        var r = StrataHtmlRenderer.Render([PSObject.AsPSObject(42), PSObject.AsPSObject("x")], [], ObjectStylesheet.Empty);
        Assert.Contains("<th>Value</th>", r.Html);
        Assert.Contains("<td>42</td>", r.Html);
    }

    [Theory]
    [InlineData("Status", "Status")]
    [InlineData("CPU(s)", "CPU_s_")]
    [InlineData("1st", "_1st")]
    [InlineData("", "_")]
    public void Column_names_become_class_names(string column, string expected) =>
        Assert.Equal(expected, StrataHtmlRenderer.ClassName(column));
}
