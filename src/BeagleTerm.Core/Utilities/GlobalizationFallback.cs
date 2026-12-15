using System.Globalization;

namespace BeagleTerm.Utilities;

/// <summary>
/// The session server on a host without ICU. .NET ends every process there at its first use of a
/// culture ("Couldn't find a valid ICU package"), and a stock Ubuntu 26.04 has none, so the host
/// script starts the daemon in .NET's invariant-globalization mode instead
/// (<c>HostIcu</c> in the GUI decides, per start).
///
/// <para>
/// <b>What the mode costs.</b> Strings compare and sort by code point instead of by language, case
/// is mapped without a culture's own rules, and every culture formats like the invariant one. Text
/// itself — UTF-8, the terminals, file names — is untouched: a terminal is a separate process.
/// </para>
/// <para>
/// <b><see cref="PredefinedVariable"/> goes with it.</b> Invariant mode alone throws for every culture
/// asked for by name (<c>[cultureinfo]'de-DE'</c> in a user's script); with it, the name is accepted
/// and the culture formats like the invariant one.
/// </para>
/// <para>
/// <b>It never reaches the user's programs.</b> The runtime reads both settings once, so the daemon
/// takes them out of its own environment at startup (<see cref="TakeFromProcess"/>) before any child
/// exists. Only the processes that are this same server started again (a live upgrade's successor, a
/// runspace host) get them back, through <see cref="ApplyTo"/>.
/// </para>
/// </summary>
public static class GlobalizationFallback
{
    public const string InvariantVariable = "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT";
    public const string PredefinedVariable = "DOTNET_SYSTEM_GLOBALIZATION_PREDEFINED_CULTURES_ONLY";

    /// <summary>Set by the launch beside the two above: they are ours to take out again, not the user's.</summary>
    public const string MarkerVariable = "BEAGLE_ICU_FALLBACK";

    /// <summary>What .NET prints when it finds no ICU.</summary>
    public const string MissingIcuMessage = "valid ICU package";

    /// <summary>The <c>env</c> words that start a process in the fallback mode.</summary>
    public const string LaunchWords = InvariantVariable + "=1 " + PredefinedVariable + "=0 " + MarkerVariable + "=1";

    /// <summary>
    /// The <c>env</c> word an <c>--attach</c>/<c>--tcp-relay</c>/<c>--upgrade-daemon</c> client always
    /// starts with. Those move bytes and start nothing, so they need no culture on any host, and a
    /// constant word survives every login shell between the GUI and the host.
    /// </summary>
    public const string RelayWord = InvariantVariable + "=1";

    /// <summary>Whether this process runs in the fallback mode because its host had no usable ICU.</summary>
    public static bool IsActive { get; private set; }

    /// <summary>
    /// Takes the launch's settings out of this process's environment and remembers that they were
    /// there. A no-op without <see cref="MarkerVariable"/>, so a user's own setting is never touched.
    /// </summary>
    /// <returns>Whether the process runs in the fallback mode.</returns>
    public static bool TakeFromProcess()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(MarkerVariable))) return IsActive;
        // The runtime reads both settings at the first use of a culture: make that happen now.
        _ = CultureInfo.CurrentCulture.CompareInfo.Compare("a", "b", CompareOptions.None);
        Environment.SetEnvironmentVariable(InvariantVariable, null);
        Environment.SetEnvironmentVariable(PredefinedVariable, null);
        Environment.SetEnvironmentVariable(MarkerVariable, null);
        return IsActive = true;
    }

    /// <summary>Gives the settings to a child that is this server started again; nothing when not in the mode.</summary>
    public static void ApplyTo(IDictionary<string, string?> environment) => ApplyTo(environment, IsActive);

    internal static void ApplyTo(IDictionary<string, string?> environment, bool active)
    {
        if (!active) return;
        environment[InvariantVariable] = "1";
        environment[PredefinedVariable] = "0";
        environment[MarkerVariable] = "1";
    }
}
