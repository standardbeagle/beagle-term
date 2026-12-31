using System.Management.Automation.Runspaces;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Makes a session's runspace this thread's default until disposed: what a script property (a file's Mode) and the
/// language helpers read through. A remote runspace cannot be a thread's default, setting it throws, and its objects
/// arrive with their values already read: for one, this changes nothing.
/// </summary>
internal readonly ref struct DefaultRunspaceScope
{
    private readonly Runspace? _previous;

    internal DefaultRunspaceScope(Runspace runspace)
    {
        _previous = Runspace.DefaultRunspace;
        if (!runspace.RunspaceIsRemote) Runspace.DefaultRunspace = runspace;
    }

    public void Dispose()
    {
        if (Runspace.DefaultRunspace != _previous) Runspace.DefaultRunspace = _previous;
    }
}
