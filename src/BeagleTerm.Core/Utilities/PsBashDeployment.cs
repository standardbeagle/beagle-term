namespace BeagleTerm.Utilities;

/// <summary>
/// Remote-host hygiene for the PsBash PowerShell module.
///
/// BeagleTerm no longer installs PsBash from PSGallery. The version-matched module
/// ships embedded in the session server (via the <c>PsBash.Core</c> package) and is
/// extracted + imported by path at runspace init (see <c>PowerShellHost.ImportPsBashModule</c>).
///
/// Older builds curled PsBash 0.1.0 from PSGallery into the user module path. That stale
/// module shadows the embedded one and fails to load (<c>Could not load assembly
/// 'PsBash.Cmdlets'</c>; <c>Cannot force the member 'ToString'</c> on <c>ls</c>). This
/// helper emits a snippet to remove any such stale gallery install so it can never be
/// picked up again.
/// </summary>
public static class PsBashDeployment
{
    private const string ModuleName = "PsBash";
    private const string ModuleRoot = $".local/share/powershell/Modules/{ModuleName}";

    /// <summary>
    /// Returns a shell script snippet that removes any PSGallery-installed PsBash module
    /// from the remote user module path. Idempotent and never fails the bootstrap chain.
    /// The embedded module bundled with the session server is the single source of truth.
    /// </summary>
    public static string GetCleanupScript()
    {
        return $"rm -rf \"$HOME/{ModuleRoot}\" 2>/dev/null || true";
    }
}
