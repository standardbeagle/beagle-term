using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// This daemon's answer to <see cref="MinimalShells"/>: decided once from its own environment and
/// instance, logged once, and applied to every terminal's executable and argv after resolution
/// (<c>process.spawn</c> and every spawn routed through <see cref="SessionManagerInstance.SpawnProcessAsync"/>,
/// and <c>session.create</c>).
/// </summary>
internal static class MinimalShellPolicy
{
    private static readonly Lazy<bool> On = new(Decide);

    /// <summary>Whether this daemon starts shells without profile or rc files.</summary>
    public static bool Enabled => On.Value;

    /// <summary>Decides (and logs) at daemon start rather than at the first terminal.</summary>
    public static void Announce() => _ = On.Value;

    /// <summary>The argv to start, given the resolved executable: unchanged unless <see cref="Enabled"/>.</summary>
    public static (string Executable, string[] Args) Apply(string executable, string[]? args) =>
        Enabled ? MinimalShells.Apply(executable, args) : (executable, args ?? []);

    private static bool Decide()
    {
        var flag = Environment.GetEnvironmentVariable(MinimalShells.Variable);
        if (flag is null) return false;
        var on = MinimalShells.IsOn(flag, BeagleTermPaths.IsDefaultInstance);
        ServerLog.Log(on
            ? $"{MinimalShells.Variable}=1: shells start without profile or rc files (instance {BeagleTermPaths.InstanceName})"
            : $"{MinimalShells.Variable}={flag} ignored{(BeagleTermPaths.IsDefaultInstance ? " on the default instance" : "")}");
        return on;
    }
}
