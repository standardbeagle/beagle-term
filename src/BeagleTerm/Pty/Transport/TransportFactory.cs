namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Creates the appropriate IPtyTransport based on TransportConfig.
/// </summary>
public static class TransportFactory
{
    /// <summary>
    /// Create a transport instance. Null config means local transport.
    /// </summary>
    public static IPtyTransport Create(TransportConfig? config)
    {
        return config switch
        {
            null => new LocalPtyTransport(),
            LocalTransportConfig => new LocalPtyTransport(),
            WslTransportConfig wsl => new WorkspacePtyTransport(
                WslConnectionManager.Default, wsl, transportKind: "wsl"),
            SshTransportConfig ssh => new SshPtyTransport(ssh),
            DockerTransportConfig docker => new DockerPtyTransport(docker),
            WorkspaceTransportConfig workspace => new WorkspacePtyTransport(
                WorkspaceConnectionManager.Default, workspace, transportKind: "workspace"),
            _ => throw new NotSupportedException($"Unknown transport config type: {config.GetType().Name}")
        };
    }
}
