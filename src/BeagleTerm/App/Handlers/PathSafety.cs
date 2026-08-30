namespace BeagleTerm.App.Handlers;

/// <summary>
/// The one path-traversal guard for GUI-side message handlers.
///
/// This existed twice — byte-equivalent copies in <see cref="TransferMessageHandler"/> and
/// <see cref="ViewMessageHandler"/>, each with its own trio of tests. Duplicated logic is a
/// maintenance cost anywhere; duplicated SECURITY logic is a latent hole, because hardening one
/// copy (a new encoding, a new separator, a new truncation trick) silently leaves the other
/// accepting what the first now rejects, and the passing tests beside it say everything is fine.
/// The security rules in AGENTS.md are load-bearing rather than stylistic for exactly this
/// reason.
///
/// This is a syntactic guard on a path STRING, and it is not containment. Anything that needs
/// real containment resolves through <c>GitRpcHandler.ResolveContainedChild</c>, which does
/// per-segment reparse-point checks plus a post-open GetFinalPathNameByHandle check to close
/// the TOCTOU. Do not mistake this for that.
/// </summary>
internal static class PathSafety
{
    /// <summary>
    /// True when <paramref name="path"/> contains a parent-directory component or a null byte.
    ///
    /// Separators are normalised first so <c>..\</c> is caught alongside <c>../</c>. The null
    /// byte check is separate and runs against the ORIGINAL string: it defends against path
    /// truncation, where everything after the NUL is dropped by a native API and a rejected
    /// suffix quietly disappears.
    /// </summary>
    internal static bool PathContainsTraversal(string path)
    {
        var normalized = path.Replace('\\', '/');

        if (normalized.Contains("/../") || normalized.EndsWith("/..") ||
            normalized.StartsWith("../") || normalized == "..")
            return true;

        if (path.Contains('\0'))
            return true;

        return false;
    }
}
