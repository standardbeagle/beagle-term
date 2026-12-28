using Microsoft.Win32;

namespace BeagleTerm.Utilities;

/// <summary>What an administrator's setting says: nothing, off, or that it cannot be read.</summary>
public enum PolicyAnswer { None, Off, Unreadable }

/// <summary>
/// An administrator's setting: a DWORD under <c>Software\Policies\BeagleTerm</c>, for the computer (HKLM) or the user (HKCU).
/// 0 turns the feature off, whatever the user chose. No value turns anything on.
/// </summary>
public static class OrganizationPolicy
{
    private const string Key = @"Software\Policies\BeagleTerm";

    /// <param name="values">Test seam: how the value is read from each place; an <see cref="int"/> is a DWORD.</param>
    public static PolicyAnswer Read(string name, params Func<object?>[] values)
    {
        if (values.Length == 0)
        {
            if (!OperatingSystem.IsWindows()) return PolicyAnswer.None;
            values = [() => Value(Registry.LocalMachine, name), () => Value(Registry.CurrentUser, name)];
        }
        var answer = PolicyAnswer.None;
        foreach (var read in values)
        {
            object? value;
            try { value = read(); }
            catch (Exception) { answer = PolicyAnswer.Unreadable; continue; }
            if (value is 0) return PolicyAnswer.Off;
            if (value is not (null or int)) answer = PolicyAnswer.Unreadable;
        }
        return answer;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static object? Value(RegistryKey hive, string name)
    {
        using var key = hive.OpenSubKey(Key);
        return key?.GetValue(name);
    }
}
