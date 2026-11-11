using System.Text.Json;

namespace BeagleTerm.PowerShell;

/// <summary>Reads the <c>argv</c> a host expanded a command line to (<c>ps.resolveLaunch</c>, <c>sm.execRouted</c>).</summary>
internal static class LaunchArgv
{
    /// <summary>The reply's <c>argv</c>; null when absent, empty, or not an array of strings.</summary>
    public static string[]? From(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("argv", out var argvEl)
            || argvEl.ValueKind != JsonValueKind.Array
            || argvEl.GetArrayLength() == 0)
            return null;

        var argv = new string[argvEl.GetArrayLength()];
        var i = 0;
        foreach (var item in argvEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            argv[i++] = item.GetString()!;
        }
        return argv;
    }
}
