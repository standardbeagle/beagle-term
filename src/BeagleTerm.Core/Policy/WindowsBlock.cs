using System.ComponentModel;

namespace BeagleTerm.Policy;

/// <summary>
/// Windows refused to start a program because a rule or a scanner said so, told from every other failed start. The one
/// place that knows the codes. Error 5 (access denied) is not one of them: it is an ordinary permission far more often.
/// </summary>
public static class WindowsBlock
{
    private const string AppLockerLog = "Event Viewer, under Applications and Services Logs > Microsoft > Windows > AppLocker";
    private const string CodeIntegrityLog = "Event Viewer, under Applications and Services Logs > Microsoft > Windows > CodeIntegrity";
    private const string AppControl = "an App Control rule (from your company, or Smart App Control in Windows Security)";

    /// <summary>What blocked it, and where Windows wrote it down.</summary>
    private static (string By, string Record)? Known(int code) => code switch
    {
        1260 => ("a rule set by the administrator of this computer (AppLocker or a software restriction policy)", AppLockerLog),
        4551 => (AppControl, CodeIntegrityLog),
        4556 => (AppControl + ", because the file has a bad reputation", CodeIntegrityLog),
        4557 => (AppControl + ", because the file is listed as unwanted software", CodeIntegrityLog),
        4558 => (AppControl + ", because it is a risky type of file that came from the internet", CodeIntegrityLog),
        4559 => (AppControl + ", because Windows could not reach its reputation service to check the file", CodeIntegrityLog),
        4580 => (AppControl + ", because the file isn't known to be safe", CodeIntegrityLog),
        4581 => (AppControl + ", because Windows could not get the file's reputation", CodeIntegrityLog),
        4582 => (AppControl + ", which names this file as not allowed", CodeIntegrityLog),
        225 or 226 => ("the antivirus on this computer, which takes the file for a threat", "the antivirus program's history (Windows Security > Protection history)"),
        _ => null,
    };

    /// <summary>The blocking error in <paramref name="ex"/> or what it wraps; null when Windows blocked nothing.</summary>
    public static int? CodeOf(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            var code = ex switch
            {
                Win32Exception win32 => win32.NativeErrorCode,
                // A program's files can be refused while they are copied. .NET keeps Windows' code in the HResult then (0x8007xxxx).
                IOException io when (io.HResult & 0xFFFF0000) == 0x80070000 => io.HResult & 0xFFFF,
                _ => 0,
            };
            if (Known(code) is not null) return code;
        }
        return null;
    }

    public static bool IsBlock(int code) => Known(code) is not null;

    /// <summary>
    /// What was blocked, by what, what still works and what to do. Fixed text around <paramref name="program"/>, which
    /// must be fit to show and to log (a file name, never a command line).
    /// </summary>
    public static string Say(string program, int code)
    {
        var (by, record) = Known(code) ?? throw new ArgumentOutOfRangeException(nameof(code), code, "not a block");
        return $"Windows did not let {program} start. It was blocked by {by}. " +
               "Your open terminals and other programs keep working. " +
               $"BeagleTerm can't change this. If you need {program}, ask whoever manages this computer to allow it, and send them this message " +
               $"(Windows error {code}). The details are in {record}.";
    }
}
