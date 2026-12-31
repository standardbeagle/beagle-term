using System.Diagnostics;
using System.Management.Automation.Runspaces;
using BeagleTerm.Core.Utilities;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The only place that asks the PowerShell SDK for its default session state (its built-in cmdlets and providers).
/// <c>DefaultSessionStateInvariantTests</c> fails on another one.
///
/// <para>
/// Workaround for PowerShell issue #28533 (fix proposed in PowerShell PR #28559): the SDK keeps what it finds in its own
/// assemblies in two static caches, cmdlets first and providers after, and takes an assembly for read as soon as it is in
/// one of them. A session built between the two writes gets every cmdlet and no provider: no FileSystem, no folder. So
/// the first default state of the process is made alone (<see cref="LoadOnce"/>), and only then does anybody get one.
/// Remove it, with <see cref="LoadOnce"/> and the statewalk model <c>powershell-load-race</c>, once the referenced SDK has
/// that fix: <c>PowerShellFirstBuildTests.TheSdkStillNeedsThis</c> fails then.
/// </para>
/// <para>
/// Lock order: a caller may hold the daemon's construction gate (<c>PowerShellWarmup</c>). The load is the SDK's work alone
/// and takes no lock of ours, no profile, module or startup file, so the two cannot wait for each other.
/// </para>
/// </summary>
internal static class DefaultSessionState
{
    private static LoadOnce s_load = NewLoad();

    /// <summary>A new default session state of the caller's own.</summary>
    /// <exception cref="BuiltInProvidersMissingException">The SDK gave a state without a file system.</exception>
    public static InitialSessionState Create()
    {
        Volatile.Read(ref s_load).Ensure();
        return Make();
    }

    /// <summary>Has the next caller load again, for a test that emptied the SDK's caches.</summary>
    internal static void ForgetLoadForTests() => Volatile.Write(ref s_load, NewLoad());

    /// <summary>How many builds the guard holds back now.</summary>
    internal static int WaitingForLoadForTests => Volatile.Read(ref s_load).Waiting;

    private static LoadOnce NewLoad() => new(static () =>
    {
        var started = Stopwatch.GetTimestamp();
        Make();
        CoreLog.Note("powershell", $"built-in cmdlets and providers loaded in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0}ms");
    }, "ps-sdk-load");

    private static InitialSessionState Make()
    {
        var state = InitialSessionState.CreateDefault();
        RequireFileSystem(state);
        return state;
    }

    /// <summary>A session without the FileSystem provider does not know its folder, so none is opened.</summary>
    internal static void RequireFileSystem(InitialSessionState state)
    {
        if (state.Providers["FileSystem"].Count > 0) return;
        CoreLog.Note("powershell", $"the default session state has no FileSystem provider: {state.Commands.Count} commands, providers: " +
                                   $"[{string.Join(", ", state.Providers.Select(p => p.Name))}]");
        throw new BuiltInProvidersMissingException();
    }
}

/// <summary>PowerShell came up without its file system. The message is fixed and may be shown to the user.</summary>
public sealed class BuiltInProvidersMissingException() : InvalidOperationException(
    "PowerShell started without its file system, so no session was opened. Restarting BeagleTerm and its session server should fix it.");
