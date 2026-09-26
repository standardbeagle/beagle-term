using Xunit;

namespace BeagleTerm.Tests;

/// <summary>
/// Every WSL integration class drives one WSL distro and its single session-server
/// daemon. <see cref="Integration.WslDaemonSurvivalTests"/> deliberately kills and
/// restarts that daemon, and a version-mismatched bootstrap runs <c>pkill</c>
/// against it. Running the classes in parallel lets that kill land on a daemon a
/// sibling just started — the recorded failure showed the daemon boot, bind the
/// socket, then "Received SIGTERM, saving state..." before
/// <c>PollForSocketAsync</c> confirmed it, which surfaced as
/// "WSL daemon process exited before socket was ready". Serialize the whole
/// fixture, exactly as <see cref="SshFixtureCollection"/> does for SSH.
/// </summary>
[CollectionDefinition("WslIntegration", DisableParallelization = true)]
public class WslIntegrationCollection
{
}
