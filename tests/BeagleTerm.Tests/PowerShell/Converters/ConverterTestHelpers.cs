using System.Management.Automation;

namespace BeagleTerm.Tests.PowerShell.Converters;

internal static class ConverterTestHelpers
{
    internal static PSObject CreatePsObject(string typeName, object properties)
    {
        var psObject = new PSObject(properties);
        psObject.TypeNames.Insert(0, typeName);
        return psObject;
    }
}
