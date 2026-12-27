namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Decides what a tar entry name may become on this computer. Pure, so every rule is unit tested on
/// any OS: <paramref name="windowsRules"/> applies the Windows name rules wherever the test runs.
/// </summary>
public static class TarEntryPath
{
    public enum Verdict
    {
        /// <summary>A relative path under the root; <c>relative</c> holds it with <c>/</c> separators.</summary>
        Ok,
        /// <summary>The archive's root itself (<c>./</c>).</summary>
        Root,
        /// <summary>Absolute, <c>..</c>, a drive, a NUL: an attempt to leave the folder. Stops the whole archive.</summary>
        Unsafe,
        /// <summary>A name this file system cannot hold. A download skips and reports it, a dropped folder is refused.</summary>
        Unrepresentable,
    }

    public static Verdict Classify(string entryName, bool windowsRules, out string relative)
    {
        relative = "";
        if (string.IsNullOrEmpty(entryName)) return Verdict.Root;
        if (entryName.Contains('\0')) return Verdict.Unsafe;
        if (entryName[0] == '/') return Verdict.Unsafe;
        if (windowsRules && (entryName[0] == '\\' || (entryName.Length >= 2 && entryName[1] == ':')))
            return Verdict.Unsafe;

        var parts = new List<string>();
        var unrepresentable = false;
        foreach (var segment in entryName.Split('/'))
        {
            if (segment is "" or ".") continue;
            if (segment == "..") return Verdict.Unsafe;
            if (windowsRules)
            {
                // A backslash is a separator to Windows: `a\..\..\x` would climb out. Refused outright.
                if (segment.Contains('\\')) return Verdict.Unsafe;
                if (!IsRepresentableOnWindows(segment)) unrepresentable = true;
            }
            parts.Add(segment);
        }
        if (parts.Count == 0) return Verdict.Root;
        relative = string.Join('/', parts);
        return unrepresentable ? Verdict.Unrepresentable : Verdict.Ok;
    }

    private static bool IsRepresentableOnWindows(string segment)
    {
        foreach (var ch in segment)
            if (ch < 32 || "<>:\"|?*".Contains(ch)) return false;
        // Windows drops a trailing dot or space, so `a.` would land on `a` — another entry's name.
        if (segment.EndsWith('.') || segment.EndsWith(' ')) return false;
        return !IsReservedWindowsName(segment);
    }

    internal static bool IsReservedWindowsName(string segment)
    {
        var stem = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
               || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '1' and <= '9');
    }
}
