using BeagleTerm.Utilities;
using Microsoft.Win32;

namespace BeagleTerm.App;

/// <summary>
/// "Start BeagleTerm when I sign in" (docs/design/windows-local-persistence.md §6.3): one value in the user's own Run key,
/// which needs no administrator. Opt-in. Windows can hold it back in two ways, and both are the user's or the company's
/// decision: they are said, never undone.
/// </summary>
internal sealed class SignInStart(string root = SignInStart.CurrentVersionKey)
{
    internal const string CurrentVersionKey = @"Software\Microsoft\Windows\CurrentVersion";
    /// <summary>Not a name <see cref="RemoteAccess.WebAutostart.IsOurs"/> takes for a web host's.</summary>
    internal const string ValueName = "BeagleTerm";

    private readonly string _run = $@"{root}\Run", _approved = $@"{root}\Explorer\StartupApproved\Run", _policy = $@"{root}\Policies\Explorer";

    /// <summary>What Settings shows. <c>HeldBack</c>: it is on, and Windows won't start the app all the same.</summary>
    internal sealed record Status(bool Offered, bool On, string? HeldBack);

    /// <summary>The app Windows would start: the installed one, on the user's ordinary data (<see cref="WindowsRestart.Applies"/>).</summary>
    public static bool Offered() => OperatingSystem.IsWindows()
        && WindowsRestart.Applies(BeagleTermPaths.IsDefaultInstance, devUrl: null, Environment.ProcessPath, AppContext.BaseDirectory);

    /// <summary>
    /// The command. The program is quoted: a user's folder can have a space in it, and Windows would try the part before it.
    /// The argument says who started it, so that a window which is there already stays the only one (<see cref="WindowStart"/>).
    /// </summary>
    internal static string CommandFor(string program) => $"\"{program}\" {WindowStart.AtSignIn}";

    public Status Read(string program)
    {
        if (!OperatingSystem.IsWindows()) return new(false, false, null);
        using var run = Registry.CurrentUser.OpenSubKey(_run);
        // Another copy of the app may have written it: on means THIS one starts.
        var on = string.Equals(run?.GetValue(ValueName) as string, CommandFor(program), StringComparison.OrdinalIgnoreCase);
        return new(true, on, on ? HeldBack() : null);
    }

    /// <summary>Writes or removes the value. A refusal (<see cref="UnauthorizedAccessException"/>) is the caller's to say.</summary>
    public Status Set(string program, bool on)
    {
        if (!OperatingSystem.IsWindows()) return new(false, false, null);
        using (var run = Registry.CurrentUser.CreateSubKey(_run, writable: true))
        {
            if (on) run.SetValue(ValueName, CommandFor(program), RegistryValueKind.String);
            else run.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        return Read(program);
    }

    /// <summary>For the uninstaller: the value names a program about to be deleted. Never throws.</summary>
    public void Remove()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(_run, writable: true);
            run?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            DiagnosticLog.Log($"[SignInStart] could not remove the sign-in entry: {ex.GetType().Name}");
        }
    }

    private string? HeldBack()
    {
        if (!OperatingSystem.IsWindows()) return null;
        // Group Policy "Do not process the legacy run list".
        if (Policy(Registry.CurrentUser) || Policy(Registry.LocalMachine))
            return "Your organization has turned off apps starting at sign-in on this computer (the Group Policy “Do not process the "
                + "legacy run list”), so Windows won't start BeagleTerm. Your IT department can change that.";
        // Task Manager's and Settings' own switch: an odd first byte is off, no value is on.
        using var approved = Registry.CurrentUser.OpenSubKey(_approved);
        return approved?.GetValue(ValueName) is byte[] { Length: > 0 } state && (state[0] & 1) == 1
            ? "Windows has BeagleTerm turned off in its own list. Turn it on in Windows Settings > Apps > Startup."
            : null;

        bool Policy(RegistryKey hive)
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var key = hive.OpenSubKey(_policy);
            return key?.GetValue("DisableCurrentUserRun") is int and not 0;
        }
    }
}
