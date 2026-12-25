# Git RPC path authority

Git RPC requests carry an explicit `cwd`. For an authenticated session-server client, that value is the trusted authority selection: the client may choose any existing Git worktree visible to the session host. It is intentionally not confined to the server startup directory or to a single configured repository root.

The server applies validation before invoking a repository operation:

1. Require a non-empty `cwd` and canonicalize it with the host path rules.
2. Require the canonical directory to exist.
3. Run the read-only `git rev-parse --is-inside-work-tree` probe from that directory.
4. Reject failures as JSON-RPC `InvalidParams`, before a mutating Git command or filesystem write runs.
5. Resolve the enclosing worktree root with `git rev-parse --show-toplevel`, rebase relative path arguments onto it, and dispatch the operation using that worktree root as the authority.

Filesystem paths nested under the authority have a narrower policy. A host-file operation such as writing resolved conflict content accepts only a non-empty relative child path. Rooted paths and lexical traversal outside the worktree root are rejected. Containment applies to the whole worktree rather than only the requested `cwd`, so a caller in `/repo/sub` can reach `/repo/other/x`. Every existing component from the worktree root to the target is inspected, and symbolic links or Windows reparse points are rejected rather than followed. This prevents an apparently contained child path from escaping through filesystem indirection. Git-native path arguments remain subject to Git's own repository semantics; the containment rule applies when the session server itself opens or writes a host file.

The threat model assumes the authenticated client is allowed to select the session host repository, but request data may still be malformed or hostile. It does not treat the client-selected repository as a sandbox for arbitrary processes, and it does not defend against a privileged local actor racing filesystem replacement between validation and use. The security objective is deterministic rejection of invalid, deleted, non-repository, rooted, traversing, and link/reparse-escaping inputs with no Git or filesystem mutation caused by the rejected RPC.
