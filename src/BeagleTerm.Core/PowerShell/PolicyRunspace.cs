using System.Management.Automation;
using System.Management.Automation.Host;
using System.Management.Automation.Runspaces;
using System.Management.Automation.Security;
using BeagleTerm.Core.Utilities;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The only place that opens a PowerShell runspace in this process, so that every one of them follows the computer's script
/// policy (AppLocker, App Control), as <c>pwsh</c> does. The SDK leaves that to its host: <c>pwsh</c> asks
/// <see cref="SystemPolicy.GetSystemLockdownPolicy"/> and limits its runspace right after opening it, before a profile or a
/// line can run (<c>ConsoleHost.DoRunspaceInitialization</c>, <c>Utils.EnforceSystemLockDownLanguageMode</c>). This does the
/// same, with the same question and the same table. <c>PolicyRunspaceInvariantTests</c> fails on a runspace opened elsewhere.
/// <para>
/// A session on another computer is not opened here: that computer's PowerShell applies its own policy.
/// </para>
/// <para>PowerShell keeps the answer for the life of the process: a policy set later holds from the next start of the process.</para>
/// </summary>
internal static class PolicyRunspace
{
    /// <summary>What the policy asks for, and why when it was not the policy that answered.</summary>
    internal readonly record struct Answer(SystemEnforcementMode Mode, string? Unanswered = null)
    {
        public bool Enforced => Mode == SystemEnforcementMode.Enforce;
    }

    /// <summary>For a test: an answer that is used when it is stricter than the computer's own, never to loosen it.</summary>
    internal static readonly AsyncLocal<Func<SystemEnforcementMode>?> AskForTests = new();

    private static string? s_logged;

    /// <summary>An open runspace on <paramref name="state"/> that follows the computer's script policy. The caller owns it.</summary>
    public static Runspace Open(InitialSessionState state, PSHost? host = null) => Open(state, host, out _);

    /// <param name="limit">Why the runspace is limited, in words for the user; null when it isn't.</param>
    /// <inheritdoc cref="Open(InitialSessionState, PSHost?)"/>
    public static Runspace Open(InitialSessionState state, PSHost? host, out string? limit)
    {
        // Asked before there is a runspace, so nothing can go wrong between opening one and limiting it.
        var answer = Ask();
        var runspace = host is null ? RunspaceFactory.CreateRunspace(state) : RunspaceFactory.CreateRunspace(host, state);
        try
        {
            runspace.Open();
            var wanted = LimitedTo(runspace.SessionStateProxy.LanguageMode, answer.Mode);
            if (runspace.SessionStateProxy.LanguageMode != wanted) runspace.SessionStateProxy.LanguageMode = wanted;
            if (runspace.SessionStateProxy.LanguageMode != wanted)
                throw new InvalidOperationException("PowerShell did not take on the language mode that the computer's script policy asks for.");
        }
        catch
        {
            runspace.Dispose();
            throw;
        }
        limit = answer.Enforced ? Say(answer) : null;
        return runspace;
    }

    /// <summary>
    /// The computer's answer. One that Windows does not give counts as an enforced policy. (PowerShell asks as well when it
    /// builds a session state: when that already fails, no session opens at all.)
    /// </summary>
    internal static Answer Ask()
    {
        var own = OperatingSystem.IsWindows() ? Ask(SystemPolicy.GetSystemLockdownPolicy) : default;
        if (AskForTests.Value is { } test && Ask(test) is var other && other.Mode > own.Mode) own = other;
        Log(own);
        return own;
    }

    internal static Answer Ask(Func<SystemEnforcementMode> question)
    {
        try
        {
            var mode = question();
            return mode is SystemEnforcementMode.None or SystemEnforcementMode.Audit or SystemEnforcementMode.Enforce
                ? new(mode)
                : new(SystemEnforcementMode.Enforce, $"an answer this version does not know ({(int)mode})");
        }
        catch (Exception ex)
        {
            return new(SystemEnforcementMode.Enforce, ex.GetType().Name);
        }
    }

    /// <summary>
    /// PowerShell's own table. Under <see cref="SystemEnforcementMode.Audit"/> the mode changes too, but the engine only records
    /// what it would have refused.
    /// </summary>
    internal static PSLanguageMode LimitedTo(PSLanguageMode mode, SystemEnforcementMode policy) => (policy, mode) switch
    {
        (SystemEnforcementMode.None, _) => mode,
        (_, PSLanguageMode.FullLanguage) => PSLanguageMode.ConstrainedLanguage,
        (SystemEnforcementMode.Audit, _) => mode,
        (_, PSLanguageMode.ConstrainedLanguage) => mode,
        _ => PSLanguageMode.NoLanguage,
    };

    internal static string Say(Answer answer) =>
        (answer.Unanswered is { } why
            ? $"Windows did not say which script policy this computer has ({why}), so this PowerShell session runs in PowerShell's limited mode (Constrained Language Mode). "
            : "PowerShell sessions follow this computer's script policy, so this one runs in PowerShell's limited mode (Constrained Language Mode). ") +
        "Programs and ordinary commands work. .NET calls, Add-Type, BeagleTerm's bash commands and its own PowerShell functions don't. " +
        "If you need them, ask whoever manages the computer.";

    private static void Log(Answer answer)
    {
        var line = answer.Unanswered is { } why
            ? $"the script policy could not be read ({why}): sessions run in ConstrainedLanguage"
            : $"script policy: {answer.Mode}";
        if (Interlocked.Exchange(ref s_logged, line) != line) CoreLog.Note("powershell", line);
    }
}
