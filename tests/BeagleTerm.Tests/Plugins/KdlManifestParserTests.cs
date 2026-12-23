using Xunit;
using BeagleTerm.Plugins;

namespace BeagleTerm.Tests.Plugins;

public class KdlManifestParserTests
{
    private const string MinimalManifest = """
        plugin {
            name "test-plugin"
            version "1.0.0"
        }
        """;

    private const string FullManifest = """
        plugin {
            name "my-widget"
            version "2.1.0"
            author "Jane Doe"
            description "A fancy widget plugin"
            license "MIT"
            beagleterm {
                min-version "0.5.0"
            }
        }
        """;

    private const string ManifestWithWidgets = """
        plugin {
            name "widget-plugin"
            version "1.0.0"
            widgets {
                widget "chart" {
                    component "dist/chart.js"
                    title "Chart Widget"
                    description "Renders charts"
                }
                widget "table" {
                    component "dist/table.js"
                    title "Table Widget"
                    description "Renders tables"
                }
            }
        }
        """;

    [Fact]
    public void Parse_MinimalManifest_ExtractsNameAndVersion()
    {
        var result = KdlManifestParser.Parse(MinimalManifest, "/work/plugins/test");

        Assert.Equal("test-plugin", result.Name);
        Assert.Equal("1.0.0", result.Version);
        Assert.Equal("/work/plugins/test", result.Directory);
    }

    [Fact]
    public void Parse_MinimalManifest_DefaultsOptionalFields()
    {
        var result = KdlManifestParser.Parse(MinimalManifest, "/work/plugins/test");

        Assert.Equal("", result.Author);
        Assert.Equal("", result.Description);
        Assert.Equal("", result.License);
        Assert.Equal("", result.MinBeagleTermVersion);
        Assert.Empty(result.Widgets);
        Assert.True(result.Enabled);
    }

    [Fact]
    public void Parse_FullManifest_ExtractsAllFields()
    {
        var result = KdlManifestParser.Parse(FullManifest, "/some/dir");

        Assert.Equal("my-widget", result.Name);
        Assert.Equal("2.1.0", result.Version);
        Assert.Equal("Jane Doe", result.Author);
        Assert.Equal("A fancy widget plugin", result.Description);
        Assert.Equal("MIT", result.License);
        Assert.Equal("0.5.0", result.MinBeagleTermVersion);
    }

    [Fact]
    public void Parse_ManifestWithWidgets_ExtractsWidgets()
    {
        var result = KdlManifestParser.Parse(ManifestWithWidgets, "/some/dir");

        Assert.Equal(2, result.Widgets.Count);

        Assert.True(result.Widgets.ContainsKey("chart"));
        Assert.Equal("dist/chart.js", result.Widgets["chart"].Component);
        Assert.Equal("Chart Widget", result.Widgets["chart"].Title);
        Assert.Equal("Renders charts", result.Widgets["chart"].Description);

        Assert.True(result.Widgets.ContainsKey("table"));
        Assert.Equal("dist/table.js", result.Widgets["table"].Component);
    }

    [Fact]
    public void Parse_MissingName_ThrowsFormatException()
    {
        var kdl = """
            plugin {
                version "1.0.0"
            }
            """;

        var ex = Assert.Throws<FormatException>(() =>
            KdlManifestParser.Parse(kdl, "/work"));
        Assert.Contains("name", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_MissingVersion_ThrowsFormatException()
    {
        var kdl = """
            plugin {
                name "test"
            }
            """;

        var ex = Assert.Throws<FormatException>(() =>
            KdlManifestParser.Parse(kdl, "/work"));
        Assert.Contains("version", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_NoPluginBlock_ThrowsFormatException()
    {
        var kdl = """
            name "test"
            version "1.0.0"
            """;

        var ex = Assert.Throws<FormatException>(() =>
            KdlManifestParser.Parse(kdl, "/work"));
        Assert.Contains("plugin", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_EmptyContent_ThrowsFormatException()
    {
        Assert.Throws<FormatException>(() =>
            KdlManifestParser.Parse("", "/work"));
    }

    [Fact]
    public void Parse_WidgetMissingComponent_ThrowsFormatException()
    {
        var kdl = """
            plugin {
                name "test"
                version "1.0.0"
                widgets {
                    widget "broken" {
                        title "No component"
                    }
                }
            }
            """;

        var ex = Assert.Throws<FormatException>(() =>
            KdlManifestParser.Parse(kdl, "/work"));
        Assert.Contains("component", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_WidgetMissingKind_ThrowsFormatException()
    {
        var kdl = """
            plugin {
                name "test"
                version "1.0.0"
                widgets {
                    widget {
                        component "dist/x.js"
                    }
                }
            }
            """;

        Assert.Throws<FormatException>(() =>
            KdlManifestParser.Parse(kdl, "/work"));
    }

    [Fact]
    public void Parse_CommentsAreIgnored()
    {
        var kdl = """
            // This is a comment
            plugin {
                name "test-plugin"
                // Another comment
                version "1.0.0"
                /* Block comment */
            }
            """;

        var result = KdlManifestParser.Parse(kdl, "/work");
        Assert.Equal("test-plugin", result.Name);
        Assert.Equal("1.0.0", result.Version);
    }

    [Fact]
    public void Parse_EscapedStrings_HandledCorrectly()
    {
        var kdl = """
            plugin {
                name "test-plugin"
                version "1.0.0"
                description "A \"quoted\" plugin with\nnewlines"
            }
            """;

        var result = KdlManifestParser.Parse(kdl, "/work");
        Assert.Equal("A \"quoted\" plugin with\nnewlines", result.Description);
    }

    [Fact]
    public void Parse_UnknownNodes_AreSkipped()
    {
        var kdl = """
            plugin {
                name "test"
                version "1.0.0"
                custom-field "ignored"
                extra-block {
                    nested "data"
                }
            }
            """;

        var result = KdlManifestParser.Parse(kdl, "/work");
        Assert.Equal("test", result.Name);
        Assert.Equal("1.0.0", result.Version);
    }

    [Fact]
    public void Parse_WidgetWithOptionalFieldsOnly()
    {
        var kdl = """
            plugin {
                name "test"
                version "1.0.0"
                widgets {
                    widget "minimal" {
                        component "dist/minimal.js"
                    }
                }
            }
            """;

        var result = KdlManifestParser.Parse(kdl, "/work");
        Assert.Single(result.Widgets);
        Assert.Equal("dist/minimal.js", result.Widgets["minimal"].Component);
        Assert.Equal("", result.Widgets["minimal"].Title);
        Assert.Equal("", result.Widgets["minimal"].Description);
    }

    [Fact]
    public void Parse_EmptyWidgetsBlock_ReturnsEmptyDictionary()
    {
        var kdl = """
            plugin {
                name "test"
                version "1.0.0"
                widgets {
                }
            }
            """;

        var result = KdlManifestParser.Parse(kdl, "/work");
        Assert.Empty(result.Widgets);
    }

    [Fact]
    public void Parse_BeagleTermBlockWithoutMinVersion_ReturnsEmptyString()
    {
        var kdl = """
            plugin {
                name "test"
                version "1.0.0"
                beagleterm {
                    other-setting "value"
                }
            }
            """;

        var result = KdlManifestParser.Parse(kdl, "/work");
        Assert.Equal("", result.MinBeagleTermVersion);
    }
}
