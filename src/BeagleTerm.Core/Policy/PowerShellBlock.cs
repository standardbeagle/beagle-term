using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.RegularExpressions;
using Microsoft.PowerShell;

namespace BeagleTerm.Policy;

/// <summary>
/// Says a PowerShell refusal in plain words: what was blocked, by which rule and who set it, what still works and what the
/// user can do. PowerShell's own message names neither the scope nor the way out. It only explains: nothing here changes a
/// policy, and no way around an administrator's rule is ever suggested.
/// </summary>
public static partial class PowerShellBlock
{
    /// <summary>The explanation for <paramref name="error"/>, or null when it is not a refusal by a rule.</summary>
    public static string? Explain(ErrorRecord? error) =>
        error is null ? null : Explain(error, ScriptPolicyScopes.Read, IsMarkedAsDownloaded);

    /// <summary><paramref name="message"/> followed by its explanation, if there is one.</summary>
    public static string WithExplanation(string message, ErrorRecord? error) =>
        Explain(error) is { } why ? $"{message}\n{why}" : message;

    internal static string? Explain(ErrorRecord error, Func<ScriptPolicyScopes> scopes, Func<string, bool> isDownloaded)
    {
        if (WindowsBlock.CodeOf(error.Exception) is { } code) return WindowsBlock.Say("this program", code);

        var id = error.FullyQualifiedErrorId ?? "";
        var message = error.Exception?.Message ?? "";
        if (id.StartsWith("ScriptContainedMaliciousContent", StringComparison.Ordinal))
            return "The antivirus on this computer stopped this command because it takes the text for a threat. " +
                   "Other commands keep working. If it is wrong, ask whoever manages the antivirus to look at it; its history has the details.";
        // Add-Type and calls across the two modes name the rule in words of their own.
        if (id.Contains("ConstrainedLanguage", StringComparison.Ordinal)
            || id.StartsWith("CannotDefineNewType", StringComparison.Ordinal)
            || id.StartsWith("CantInvokeCallOperatorAcrossLanguageBoundaries", StringComparison.Ordinal))
            return "PowerShell is running in its limited mode (Constrained Language Mode). An administrator usually turns it on with " +
                   "AppLocker or App Control; the settings of a remote session can too. Programs and ordinary commands keep working; .NET calls, " +
                   "Add-Type and some scripts don't. Ask whoever manages the computer to allow more, for example by approving the script.";

        var disabled = message.Contains("running scripts is disabled", StringComparison.OrdinalIgnoreCase);
        if (!disabled && !(id.StartsWith("UnauthorizedAccess", StringComparison.Ordinal)
                           && error.CategoryInfo.Category == ErrorCategory.SecurityError)) return null;

        if (message.Contains("software restriction policies", StringComparison.OrdinalIgnoreCase))
            return "This script was blocked by a rule set by the administrator of the computer (AppLocker, App Control or a software restriction policy). " +
                   "Commands you type and other programs keep working. Only the administrator can allow the script; send them its full path.";

        // PowerShell's own words are enough: the file could not be read, or the user said no to this publisher.
        if (message.Contains("content could not be read", StringComparison.OrdinalIgnoreCase)
            || message.Contains("because you opted", StringComparison.OrdinalIgnoreCase)) return null;

        // The rules of another computer decide for its session, and this one's say nothing about them.
        var remote = error is RemotingErrorRecord;
        var deciding = remote ? null : scopes().Deciding;
        var policy = deciding?.Policy ?? (disabled ? ExecutionPolicy.Restricted : ExecutionPolicy.Undefined);
        var who = remote ? "The PowerShell setting of the other computer" : Who(deciding?.Scope, disabled);
        var admins = deciding?.Scope is ExecutionPolicyScope.MachinePolicy or ExecutionPolicyScope.UserPolicy;
        var path = PathIn(message);
        const string works = "Commands you type and programs keep working.";

        // What may be offered: nothing against an administrator's rule, and nothing certain for a computer whose settings are not known here.
        string Out(string way) => admins ? AskTheAdministrator : remote ? AskThere : way;

        if (disabled)
            return $"{who} doesn't let any script file run (Restricted). {works} " +
                   Out($"To allow scripts written on this computer, and downloaded ones only when they are signed, run: {Allow(deciding?.Scope)}");

        // Signed, but changed since or by a publisher nobody here trusts: a warning about the file, so no way to run it anyway.
        if (message.Contains("hash of the file does not match", StringComparison.OrdinalIgnoreCase)
            || message.Contains("signer is not trusted", StringComparison.OrdinalIgnoreCase)
            || message.Contains("explicitly not trusted", StringComparison.OrdinalIgnoreCase))
            return $"{who} doesn't let this script run because its signature was not accepted. It may have been changed after it was signed, or its " +
                   $"publisher isn't trusted here. {works} Get a fresh copy from whoever wrote it, or ask them why. " +
                   (admins ? AskTheAdministrator : "PowerShell's message above says which it is.");

        // Windows PowerShell answers in its own language, so the reason may not be known here: nothing is guessed about the file.
        if (!message.Contains("not digitally signed", StringComparison.OrdinalIgnoreCase))
            return $"{who} doesn't let this script run; PowerShell's message above gives the reason. {works} " +
                   Out("Get-ExecutionPolicy -List shows the setting that decides.");

        if (policy == ExecutionPolicy.AllSigned)
            return $"{who} only lets scripts run that are signed by a publisher the computer trusts (AllSigned), and this one isn't. {works} " +
                   Out($"Sign the script, or allow unsigned scripts written on this computer: {Allow(deciding?.Scope)}");

        if (path is not null && Wsl(path) is { } intranet)
            return $"{who} treats {path} as a file from the internet, and only lets those run when they are signed. {works} " +
                   Out($"Windows trusts the same file under its other name: {intranet}");

        if (path is not null && !remote && isDownloaded(path))
            return $"{who} only lets downloaded scripts run when they are signed (RemoteSigned), and Windows has marked this file as downloaded. " +
                   $"{works} Scripts written on this computer run too. " +
                   Out($"If you know the file and trust it, run: Unblock-File -LiteralPath {Quoted(path)}");

        return $"{who} doesn't let this script run because it isn't signed by a publisher the computer trusts. {works} " +
               Out("Get-ExecutionPolicy -List shows the setting that decides.");
    }

    private const string AskThere =
        "Get-ExecutionPolicy -List, run there, shows which setting decides. If it is MachinePolicy or UserPolicy, only that computer's administrator can change it.";

    private const string AskTheAdministrator =
        "It is set by Group Policy, so only your administrator can change it. Send them this message and the script's full path.";

    private static string Who(ExecutionPolicyScope? scope, bool disabled) => scope switch
    {
        ExecutionPolicyScope.MachinePolicy => "Your organization's Group Policy for this computer",
        ExecutionPolicyScope.UserPolicy => "Your organization's Group Policy for your account",
        ExecutionPolicyScope.Process => "The PowerShell setting of this session",
        ExecutionPolicyScope.CurrentUser => "The PowerShell setting of your account",
        ExecutionPolicyScope.LocalMachine => "The PowerShell setting for everyone on this computer",
        _ => disabled ? "Windows' own default, because nobody has chosen a setting," : "The PowerShell setting of this computer",
    };

    /// <summary>A narrower scope wins over a wider one, so the session's own setting can only be changed there.</summary>
    private static string Allow(ExecutionPolicyScope? scope) =>
        $"Set-ExecutionPolicy RemoteSigned -Scope {(scope == ExecutionPolicyScope.Process ? "Process" : "CurrentUser")}";

    private static string? PathIn(string message) =>
        FileCannotBeLoaded().Match(message) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary><c>\\wsl.localhost\X</c> is in Windows' internet zone and <c>\\wsl$\X</c>, the same folder, in the intranet zone.</summary>
    private static string? Wsl(string path) =>
        path.StartsWith(@"\\wsl.localhost\", StringComparison.OrdinalIgnoreCase) ? @"\\wsl$\" + path[@"\\wsl.localhost\".Length..] : null;

    private static string Quoted(string path) => $"'{path.Replace("'", "''")}'";

    /// <summary>The mark a browser or mail program leaves on a file: zone 3 (internet) or 4 (restricted).</summary>
    private static bool IsMarkedAsDownloaded(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var mark = new StreamReader(path + ":Zone.Identifier");
            for (var i = 0; i < 20 && mark.ReadLine() is { Length: < 4096 } line; i++)
                if (line.Trim() is "ZoneId=3" or "ZoneId=4") return true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    [GeneratedRegex(@"\bFile (.{1,1024}?) cannot be loaded", RegexOptions.Singleline)]
    private static partial Regex FileCannotBeLoaded();
}
