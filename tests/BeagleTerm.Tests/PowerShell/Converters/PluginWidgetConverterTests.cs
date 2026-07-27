using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Converters;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Converters;

[Trait("Category", "Converters")]
public class PluginWidgetConverterTests
{
    private readonly PluginWidgetConverter _sut = new();

    // ---- __BeagleWidget Detection ----

    [Fact]
    public void TryConvert_WithBeagleWidget_ReturnsPluginKind()
    {
        var psObject = CreatePluginPsObject("MyPlugin.WeatherCard", "weatherCard", new
        {
            City = "Seattle",
            Temperature = 72,
            Condition = "Sunny"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.Plugin, result.Kind);
        Assert.Equal("weatherCard", result.Widget);
    }

    [Fact]
    public void TryConvert_WithoutBeagleWidget_ReturnsNull()
    {
        var psObject = new PSObject(new { Name = "test", Value = 42 });
        psObject.TypeNames.Insert(0, "SomeType");

        var result = _sut.TryConvert(psObject);

        Assert.Null(result);
    }

    [Fact]
    public void TryConvert_EmptyWidgetValue_ReturnsNull()
    {
        var psObject = new PSObject(new { Name = "test" });
        psObject.TypeNames.Insert(0, "SomeType");
        psObject.Properties.Add(new PSNoteProperty("__BeagleWidget", ""));

        var result = _sut.TryConvert(psObject);

        Assert.Null(result);
    }

    [Fact]
    public void TryConvert_NullWidgetValue_ReturnsNull()
    {
        var psObject = new PSObject(new { Name = "test" });
        psObject.TypeNames.Insert(0, "SomeType");
        psObject.Properties.Add(new PSNoteProperty("__BeagleWidget", null));

        var result = _sut.TryConvert(psObject);

        Assert.Null(result);
    }

    // ---- Plugin-Defined PSTypeName ----

    [Fact]
    public void TryConvert_CustomTypeName_PreservedInResult()
    {
        var psObject = CreatePluginPsObject("MyPlugin.DashboardWidget", "dashboard", new
        {
            Title = "System Status",
            CpuUsage = 45.2
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("MyPlugin.DashboardWidget", result.TypeName);
    }

    [Fact]
    public void TryConvert_NoCustomTypeName_UsesPSCustomObject()
    {
        var psObject = new PSObject();
        psObject.Properties.Add(new PSNoteProperty("__BeagleWidget", "myWidget"));
        psObject.Properties.Add(new PSNoteProperty("Value", 42));

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("PSCustomObject", result.TypeName);
    }

    // ---- Display Names ----

    [Fact]
    public void TryConvert_DisplayName_UsesLastTypeNameSegment_WhenToStringMatchesTypeName()
    {
        // Wrap a string that matches the type name so ToString() == typeName
        var psObject = new PSObject("MyPlugin.WeatherCard");
        psObject.TypeNames.Insert(0, "MyPlugin.WeatherCard");
        psObject.Properties.Add(new PSNoteProperty("__BeagleWidget", "weatherCard"));

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("WeatherCard", result.DisplayName);
    }

    [Fact]
    public void TryConvert_DisplayName_UsesToString_WhenDistinctFromTypeName()
    {
        var psObject = CreatePluginPsObject("MyPlugin.WeatherCard", "weatherCard", new
        {
            City = "Portland"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        // Anonymous object ToString() produces something like "{ City = Portland }"
        Assert.NotEqual("MyPlugin.WeatherCard", result.DisplayName);
        Assert.False(string.IsNullOrWhiteSpace(result.DisplayName));
    }

    // ---- Dynamic Property Extraction ----

    [Fact]
    public void TryConvert_ExtractsAllNonPsNonWidgetProperties()
    {
        var psObject = CreatePluginPsObject("TestPlugin.Item", "testWidget", new
        {
            Name = "item-1",
            Count = 5,
            Active = true
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.True(result.Properties.ContainsKey("Name"));
        Assert.True(result.Properties.ContainsKey("Count"));
        Assert.True(result.Properties.ContainsKey("Active"));
        Assert.False(result.Properties.ContainsKey("__BeagleWidget"));
    }

    [Fact]
    public void TryConvert_ExcludesPsPrefixedProperties()
    {
        var psObject = CreatePluginPsObject("TestPlugin.Item", "testWidget", new
        {
            Name = "test"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.DoesNotContain(result.Properties.Keys, k => k.StartsWith("PS"));
    }

    // ---- Dynamic Column Definitions ----

    [Fact]
    public void TryConvert_CreatesColumnsFromProperties()
    {
        var psObject = CreatePluginPsObject("TestPlugin.Item", "testWidget", new
        {
            Name = "widget",
            Score = 95,
            Status = "Active"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "Score");
        Assert.Contains(result.Columns, c => c.Name == "Status");
        Assert.DoesNotContain(result.Columns, c => c.Name == "__BeagleWidget");
    }

    [Fact]
    public void TryConvert_ColumnLabelsMatchNames()
    {
        var psObject = CreatePluginPsObject("TestPlugin.Item", "testWidget", new
        {
            MyProperty = "value"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var col = result.Columns.First(c => c.Name == "MyProperty");
        Assert.Equal("MyProperty", col.Label);
    }

    // ---- Column Values ----

    [Fact]
    public void TryConvert_ColumnValues_MatchPropertyOrder()
    {
        var psObject = CreatePluginPsObject("TestPlugin.Item", "testWidget", new
        {
            Alpha = "first",
            Beta = 42,
            Gamma = "third"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(result.Columns.Count, result.ColumnValues.Count);

        for (int i = 0; i < result.Columns.Count; i++)
        {
            var colName = result.Columns[i].Name;
            var expectedValue = result.Properties[colName]?.ToString() ?? "";
            Assert.Equal(expectedValue, result.ColumnValues[i]);
        }
    }

    [Fact]
    public void TryConvert_NullPropertyValue_ColumnValueIsEmpty()
    {
        var psObject = new PSObject();
        psObject.TypeNames.Insert(0, "TestPlugin.Item");
        psObject.Properties.Add(new PSNoteProperty("__BeagleWidget", "testWidget"));
        psObject.Properties.Add(new PSNoteProperty("NullProp", null));

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var idx = result.Columns.FindIndex(c => c.Name == "NullProp");
        Assert.True(idx >= 0);
        Assert.Equal("", result.ColumnValues[idx]);
    }

    // ---- Error Handling ----

    [Fact]
    public void TryConvert_PropertyReadError_SetsErrorPlaceholder()
    {
        var psObject = new PSObject();
        psObject.TypeNames.Insert(0, "TestPlugin.Broken");
        psObject.Properties.Add(new PSNoteProperty("__BeagleWidget", "brokenWidget"));
        psObject.Properties.Add(new PSNoteProperty("GoodProp", "works"));
        // PSScriptProperty with a getter that throws triggers the catch block
        var badProp = new PSScriptProperty(
            "BadProp",
            System.Management.Automation.ScriptBlock.Create("throw 'fail'"));
        psObject.Properties.Add(badProp);

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("works", result.Properties["GoodProp"]);
        Assert.Equal("<error reading value>", result.Properties["BadProp"]);

        var badIdx = result.Columns.FindIndex(c => c.Name == "BadProp");
        Assert.True(badIdx >= 0);
        Assert.Equal("<error>", result.ColumnValues[badIdx]);
    }

    // ---- ObjectData Shape ----

    [Fact]
    public void TryConvert_IsExpandable_IsFalse()
    {
        var psObject = CreatePluginPsObject("TestPlugin.Item", "testWidget", new
        {
            Name = "test"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.False(result.IsExpandable);
    }

    [Fact]
    public void TryConvert_Id_IsNonEmpty()
    {
        var psObject = CreatePluginPsObject("TestPlugin.Item", "testWidget", new
        {
            Name = "test"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.False(string.IsNullOrEmpty(result.Id));
    }

    // ---- Multiple Widget Types ----

    [Theory]
    [InlineData("chartWidget")]
    [InlineData("mapView")]
    [InlineData("customTable")]
    [InlineData("status-panel")]
    public void TryConvert_DifferentWidgetNames_PreservedInResult(string widgetName)
    {
        var psObject = CreatePluginPsObject("TestPlugin.Item", widgetName, new
        {
            Data = "test"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(widgetName, result.Widget);
        Assert.Equal(ObjectKind.Plugin, result.Kind);
    }

    // ---- Helper ----

    private static PSObject CreatePluginPsObject(string typeName, string widgetName, object properties)
    {
        var psObject = new PSObject(properties);
        psObject.TypeNames.Insert(0, typeName);
        psObject.Properties.Add(new PSNoteProperty("__BeagleWidget", widgetName));
        return psObject;
    }
}
