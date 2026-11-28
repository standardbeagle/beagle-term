using BeagleTerm.SessionServer.Capabilities.CodeIntel;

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
        DbRpcHandler db,
        ProcessInfoRpcHandler processInfo,
        PasteRpcHandler paste,
        CodeIntelRpcHandler codeIntel)
    {
        Catalog = catalog;
        Capabilities = capabilities;
        FileTree = fileTree;
        Git = git;
        Db = db;
        ProcessInfo = processInfo;
        Paste = paste;
        CodeIntel = codeIntel;
    }

    public CapabilityCatalog Catalog { get; }
    public CapabilitiesRpcHandler Capabilities { get; }
    public FileTreeRpcHandler FileTree { get; }
    public GitRpcHandler Git { get; }
    public DbRpcHandler Db { get; }
    public ProcessInfoRpcHandler ProcessInfo { get; }
    public PasteRpcHandler Paste { get; }
    public CodeIntelRpcHandler CodeIntel { get; }

    public static CapabilityComposition Create()
    {
        var catalog = new CapabilityCatalog();
        var fileTree = new FileTreeRpcHandler();
        var git = new GitRpcHandler(new TaskWorktreeRegistry(
            Path.Combine(BeagleTerm.Utilities.BeagleTermPaths.DataDirectory, "task-worktrees.json")));
        var db = new DbRpcHandler();
        var processInfo = new ProcessInfoRpcHandler();
        var paste = new PasteRpcHandler(
            Path.Combine(BeagleTerm.Utilities.BeagleTermPaths.DataDirectory, "pasted-images"));
        catalog.Register(fileTree);
        catalog.Register(git);
        catalog.Register(db);
        catalog.Register(processInfo);
        catalog.Register(paste);
        // The host's providers (lci, …) in BEAGLE_CODEINTEL_PROVIDERS order. One registry per
        // daemon, shared with the PowerShell surface (CodeIntelPowerShellService), so both ask the
        // same index server per root.
        var codeIntel = new CodeIntelRpcHandler(CodeIntelRegistry.ForHost);
        catalog.Register(codeIntel);

        return new CapabilityComposition(
            catalog,
            new CapabilitiesRpcHandler(catalog),
            fileTree,
            git,
            db,
            processInfo,
            paste,
            codeIntel);
    }

    public void Dispose()
    {
        Db.Dispose();
        FileTree.Dispose();
    }
}
