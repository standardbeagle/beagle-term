namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Owns the capability handlers used for advertisement and RPC dispatch.
/// Keep construction and catalog registration here so every server mode exposes
/// the same handlers exactly once.
/// </summary>
internal sealed class CapabilityComposition : IDisposable
{
    private CapabilityComposition(
        CapabilityCatalog catalog,
        CapabilitiesRpcHandler capabilities,
        FileTreeRpcHandler fileTree,
        GitRpcHandler git,
        DbRpcHandler db)
    {
        Catalog = catalog;
        Capabilities = capabilities;
        FileTree = fileTree;
        Git = git;
        Db = db;
    }

    public CapabilityCatalog Catalog { get; }
    public CapabilitiesRpcHandler Capabilities { get; }
    public FileTreeRpcHandler FileTree { get; }
    public GitRpcHandler Git { get; }
    public DbRpcHandler Db { get; }

    public static CapabilityComposition Create()
    {
        var catalog = new CapabilityCatalog();
        var fileTree = new FileTreeRpcHandler();
        var git = new GitRpcHandler();
        var db = new DbRpcHandler();
        catalog.Register(fileTree);
        catalog.Register(git);
        catalog.Register(db);

        return new CapabilityComposition(
            catalog,
            new CapabilitiesRpcHandler(catalog),
            fileTree,
            git,
            db);
    }

    public void Dispose()
    {
        Db.Dispose();
        FileTree.Dispose();
    }
}
