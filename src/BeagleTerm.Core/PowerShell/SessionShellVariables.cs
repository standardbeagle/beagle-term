using System.Management.Automation.Runspaces;
using System.Reflection;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Makes ps-bash keep ONE session's shell variables in that session's <see cref="SessionEnvironment"/>
/// (<c>PsBash.Cmdlets.ShellVariablesSession</c>, ps-bash <c>docs/specs/environment-model.md</c> section 15).
/// </summary>
/// <remarks>
/// A bash line reads <c>$x</c> through the <c>Env:</c> drive, which is the session's own
/// (<see cref="SessionEnvironmentProvider"/>). ps-bash's commands do not: arithmetic, <c>read</c>,
/// <c>printf -v</c> and <c>[[ -v ]]</c> ask ps-bash's own store, which is the PROCESS environment until a host
/// attaches another. Without this the two halves of a line disagreed: <c>x=5; echo $((x*2))</c> printed 0, and
/// <c>read name</c> wrote where every session of the daemon could see it.
/// </remarks>
internal static class SessionShellVariables
{
    /// <summary>
    /// Attaches <paramref name="environment"/> to <paramref name="runspace"/>. Returns what detaches it, or null when
    /// this session has no ps-bash or one without the hook (before 0.15.16), which then keeps the process environment.
    /// </summary>
    public static IDisposable? Attach(Runspace runspace, SessionEnvironment environment)
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = runspace;
            ps.AddScript("'PsBash.Cmdlets.ShellVariablesSession' -as [type]");
            if (ps.Invoke().Select(o => o?.BaseObject).OfType<Type>().FirstOrDefault() is not { } type) return null;

            const BindingFlags stat = BindingFlags.Public | BindingFlags.Static;
            var attach = type.GetMethod("Attach", stat,
            [
                typeof(Runspace), typeof(Func<string, string?>), typeof(Action<string, string?>),
                typeof(Func<IReadOnlyCollection<KeyValuePair<string, string>>>),
            ]);
            var detach = type.GetMethod("Detach", stat, [typeof(Runspace)]);
            if (attach is null || detach is null) return null;

            Func<string, string?> get = environment.Get;
            Action<string, string?> set = environment.Set;
            Func<IReadOnlyCollection<KeyValuePair<string, string>>> entries = environment.Snapshot;
            attach.Invoke(null, [runspace, get, set, entries]);
            return new Attachment(() => detach.Invoke(null, [runspace]));
        }
        catch (Exception ex)
        {
            PowerShellHost.StageLogger?.Invoke(
                $"session shell variables not attached: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private sealed class Attachment(Action detach) : IDisposable
    {
        private Action? _detach = detach;
        public void Dispose() => Interlocked.Exchange(ref _detach, null)?.Invoke();
    }
}
