using System.Reflection;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>server.capabilities</c> — what this daemon is and what it can do, so a client
/// (<c>beaglectl capabilities</c>, agnt) picks its features up front instead of learning them from
/// failed calls.
///
/// <para>
/// <b>The daemon answers from its own dispatch table, never from a list kept beside it.</b>
/// <c>methods</c> is every method the daemon dispatches (<see cref="SessionServer.RegisteredMethods"/>,
/// the same set the dispatch-ordering coverage test holds to a policy), and <c>features</c> is every
/// option-level feature a handler declared next to the method that implements it
/// (<see cref="RpcHandlerBase.Feature"/>, e.g. <c>msg.send.whenReady</c>). A method that is added is
/// reported; one that is removed is not. A client asks for a method by name and never by version.
/// </para>
/// <para>
/// <c>window</c> is whether a BeagleTerm window is subscribed to this daemon right now — the same
/// test <c>window.call</c> makes before it hands a request on, so <c>true</c> means a window verb
/// (<c>beaglectl editor</c>, <c>browser</c>, <c>open --panel</c>) has somewhere to go.
/// </para>
/// </summary>
internal static class ServerCapabilities
{
    internal const string Method = "server.capabilities";

    /// <summary>The daemon's build: its informational version (version + commit), else its assembly version.</summary>
    internal static string Version { get; } =
        typeof(ServerCapabilities).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(ServerCapabilities).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    internal sealed record Reply(
        string Version,
        string InstanceId,
        string Instance,
        int Pid,
        bool Window,
        IReadOnlyList<string> Methods,
        IReadOnlyList<string> Features);

    internal static Reply Build(IEnumerable<string> methods, IEnumerable<string> features, bool window, string instanceId) =>
        new(Version, instanceId, BeagleTermPaths.InstanceName, Environment.ProcessId, window,
            methods.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            features.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
}
