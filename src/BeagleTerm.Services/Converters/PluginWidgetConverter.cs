using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using static BeagleTerm.PowerShell.ObjectTypeConverterHelpers;

namespace BeagleTerm.PowerShell.Converters;

/// <summary>
/// Converts any PSCustomObject with a __BeagleWidget property to an ObjectData.
/// This enables community/plugin widgets without needing a hardcoded TypeName mapping.
/// </summary>
internal sealed class PluginWidgetConverter : IObjectTypeConverter
{
    public ObjectData? TryConvert(PSObject psObject)
    {
        var widgetProp = psObject.Properties["__BeagleWidget"];
        if (widgetProp == null)
            return null;

        var widgetValue = widgetProp.Value?.ToString();
        if (string.IsNullOrEmpty(widgetValue))
            return null;

        var props = new Dictionary<string, object?>();
        var columns = new List<ColumnDef>();
        var columnValues = new List<string>();

        foreach (var prop in psObject.Properties.Where(p => p.IsGettable && !p.Name.StartsWith("PS") && p.Name != "__BeagleWidget"))
        {
            try
            {
                var value = ConvertPropertyValue(prop.Value);
                props[prop.Name] = value;
                columns.Add(new ColumnDef { Name = prop.Name, Label = prop.Name });
                columnValues.Add(value?.ToString() ?? "");
            }
            catch
            {
                props[prop.Name] = "<error reading value>";
                columns.Add(new ColumnDef { Name = prop.Name, Label = prop.Name });
                columnValues.Add("<error>");
            }
        }

        var typeName = psObject.TypeNames.FirstOrDefault() ?? "PSCustomObject";
        var displayName = psObject.ToString();
        if (string.IsNullOrWhiteSpace(displayName) || displayName == typeName)
        {
            displayName = typeName.Split('.').Last();
        }

        return new ObjectData
        {
            Id = Guid.NewGuid().ToString(),
            TypeName = typeName,
            DisplayName = displayName,
            Kind = ObjectKind.Plugin,
            Properties = props,
            IsExpandable = false,
            Widget = widgetValue,
            Columns = columns,
            ColumnValues = columnValues
        };
    }
}
