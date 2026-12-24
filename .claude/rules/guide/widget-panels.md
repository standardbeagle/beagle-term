---
paths:
  - "src/BeagleTerm.Frontend/src/lib/components/widgets/Widget*.svelte"
  - "src/BeagleTerm.Frontend/src/lib/components/widgets/Git*.svelte"
  - "src/BeagleTerm.Frontend/src/lib/stores/widget-panels.svelte.ts"
  - "src/BeagleTerm/App/Handlers/GitMessageHandler.cs"
---

# Widget panels

**Widget panels bind to the repository they were spawned from, not to whatever is focused.** Rich
git views live beside the terminals on a desktop (`widget-panels.svelte.ts` + `WidgetPanel.svelte`),
and each is identified by **(sessionManagerId, repoPath, kind)**. Both halves come from the object
that spawned it — `sm:object`'s `sessionId`, and the `RepoPath` the git PowerShell functions now
emit — so a panel keeps reporting on one working tree while the session it came from moves on.
`git status`, `cd ../web`, `git status` therefore yields two panels, not one that silently changed
meaning while keeping its title. Binding to the session's *live* cwd is the failure mode this exists
to prevent, and `GitMessageHandler` has always taken `cwd` as an explicit override for exactly this
(`GetString(payload,"cwd") ?? session?.Cwd`).

**What persists is the binding, never the contents.** A panel's data is a snapshot of a repository
that will have moved on, so restore re-derives it. The durable half of the binding is
`ownerProcessId`, not `sessionManagerId`: a session-manager id is minted per connect and means
nothing after a restart, while the process id is layout-persisted, so restore resolves the process
to whatever session it ends up with (`widgetPanelStore.bindSession`). A panel whose owner has not
reconnected comes back **frozen**, never dropped — an unresolvable binding is not proof the
repository is gone, and deleting layout state on a failed restore is what eroded desktops before.
Only kinds that can re-derive their own contents are persisted at all (`SELF_REFRESHING`):
`gitDag`/`gitBlame` need arguments the binding does not carry, so they would come back permanently
blank, which is worse than not restoring them.

**Two producers feed a git panel and they disagree.** The PowerShell object it was spawned from is
PascalCase with string file states; the `git.status` RPC it refreshes with is camelCase with ordinal
enums (`JsonRpcProtocol` camelCases and has no string enum converter). `normalizeStatusReply`
converts the second into the first — without it, staging or committing refreshed the panel into
blank fields.

**Disconnect and Close are separate panel controls, deliberately.** Disconnect freezes: the client
short-circuits, in-flight calls abort, the last data stays on screen marked stale, and Reconnect
resumes against the same binding. Close removes the panel and disposes its client. Collapsing them
would mean the only way to stop a panel querying a repository is to lose the view of it. A refresh
arriving for a frozen panel is recorded as staleness, never applied — otherwise Disconnect would
mean nothing.

Widgets never choose a session. `WidgetRenderer` keeps two loader maps: plain widgets get `data`
alone and can never acquire a binding, session-bound ones require a `GitClient` and cannot render
without one. Before this the five git widgets sent all 47 `git:*` methods with neither a session id
nor a correlation id, so every request ran against whatever session the handler defaulted to and
every reply was a broadcast any other open git widget also consumed — and they were unreachable
anyway: nothing constructed a `{type:'widget'}` output and `ObjectData.widget` was read by no one.
