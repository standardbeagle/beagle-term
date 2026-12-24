using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell;
using Microsoft.PowerShell;

namespace BeagleTerm.Policy;

/// <summary>PowerShell's execution policy and who set it: each scope in the order PowerShell asks them.</summary>
public sealed record ScriptPolicyScopes(IReadOnlyList<(ExecutionPolicyScope Scope, ExecutionPolicy Policy)> All)
{
    public static readonly ScriptPolicyScopes Unknown = new([]);

    private static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(5);
    private static readonly Lock Gate = new();
    private static (long At, ScriptPolicyScopes Read)? _last;

    /// <summary>The scope that decides, or null when none is set and Windows' default (Restricted) applies, or nothing could be read.</summary>
    public (ExecutionPolicyScope Scope, ExecutionPolicy Policy)? Deciding
    {
        get
        {
            foreach (var one in All)
                if (one.Policy != ExecutionPolicy.Undefined) return one;
            return null;
        }
    }

    /// <summary>
    /// Asks PowerShell itself, in a runspace of its own: this is called from inside a running command, whose runspace is
    /// busy. Read only after a script was refused, and kept a few seconds so a loop of refusals reads it once.
    /// </summary>
    public static ScriptPolicyScopes Read()
    {
        lock (Gate)
        {
            if (_last is { } last && Environment.TickCount64 - last.At < KeepFor.TotalMilliseconds) return last.Read;
            ScriptPolicyScopes read;
            try
            {
                using var runspace = RunspaceFactory.CreateRunspace(DefaultSessionState.Create());
                runspace.Open();
                using var ps = System.Management.Automation.PowerShell.Create();
                ps.Runspace = runspace;
                read = new(ps.AddCommand("Get-ExecutionPolicy").AddParameter("List").Invoke()
                    .Select(o => (Value<ExecutionPolicyScope>(o, "Scope"), Value<ExecutionPolicy>(o, "ExecutionPolicy"))).ToList());
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[policy] the execution policy could not be read: {ex.GetType().Name}: {ex.Message}");
                read = Unknown;
            }
            _last = (Environment.TickCount64, read);
            return read;
        }
    }

    private static T Value<T>(PSObject from, string name) => LanguagePrimitives.ConvertTo<T>(from.Properties[name].Value);
}
