
namespace BeagleTerm.SessionServer.Fleet;

/// <summary>The hub step guard (stub: the rule follows).</summary>
internal static class HubStepGuard
{
    public const string Method = "guard.check";
    public const string OptOutVar = "BEAGLE_HUB_GUARD";
    public const string DirVar = "BEAGLE_HUB_GUARD_DIR";
    public const string ShimDirName = "hub-guard";
    public static readonly IReadOnlyList<string> Tools = ["go", "dotnet", "npm", "pnpm", "yarn", "bun", "cargo", "pytest", "py.test", "make"];

    internal enum Weight { NotAStep, Small, Heavy }

    internal sealed record TmanConfig(string OverrideEnv, string? Advice, bool HasHubSteps)
    {
        public static TmanConfig? Parse(string? text) => throw new NotImplementedException();
    }

    internal sealed record Decision(string Action, IReadOnlyList<string>? Exec, string? Message);

    internal static Weight Classify(string tool, IReadOnlyList<string> args) => throw new NotImplementedException();

    internal static Decision Decide(string tool, string real, IReadOnlyList<string> args, string? tman, string? agent, bool hubOk,
        TmanConfig config) => throw new NotImplementedException();

    internal static bool Enabled(TmanConfig? config, string? daemonSays) => throw new NotImplementedException();

    internal static bool HubOk(IReadOnlyDictionary<string, string> environ, string overrideEnv) => throw new NotImplementedException();

    internal static string? AgentAbove(int asker, int daemonPid, Func<int, AgentProcessDetector.ProcInfo?> lookup) => throw new NotImplementedException();

    internal static string? EnsureShims(string root, string bctl) => throw new NotImplementedException();

    internal static void ApplyEnvironment(Dictionary<string, string> env, IReadOnlyDictionary<string, string?>? overlay, string? bctl,
        string? shimRoot, TmanConfig? config, string? daemonSays) => throw new NotImplementedException();
}
