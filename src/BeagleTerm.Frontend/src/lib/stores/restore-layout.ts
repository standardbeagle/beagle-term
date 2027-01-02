/**
 * Draws the desktops of a layout reply into the store — all of them on a reload, one on a reattach — and sets off what
 * each holds: its processes' connects, and its recorded attachments partitioned by kind.
 */
import { flushSync } from 'svelte';
import { send } from '$lib/stores/messages';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { browserPanelStore } from '$lib/stores/browser-panels.svelte';
import { taskStore } from '$lib/stores/tasks.svelte';
import { agentDetail } from './agent-detail.svelte';
import { noticeColumn } from '$lib/stores/notice-column.svelte';
import { viewerFolderLinks } from './viewer-folder-links';
import { servedPageLinks } from './served-page-links.svelte';
import { identityFromPayload } from '$lib/utils/editor-file';
import { type Desktop, type DesktopProcess, type SourceKind, isViewProcess } from '$lib/types/desktop';
import {
  type DesktopAttachmentWire, type PendingOverlayRestore, type RecordedAgentSession,
  type RecordedPtySession, fallbackForegroundProcessId
} from './desktop-shared';
import { isReadonlyRow } from '$lib/utils/readonly-terminal';
import { parsePlace } from '$lib/utils/process-place';
import { agentProcesses } from './agent-processes.svelte';
import { consoleStore, type ShellRow } from './console.svelte';
import { dockStore } from './dock.svelte';
import { paneTabs } from './pane-tabs.svelte';
import type { RestoreDeps, RecordedByDesktop } from './desktop-restore';
import type { DetachedProcessBinding, DetachedDesktops } from './restore-detached-desktops';
import type { AgentRestore } from './restore-agents';
import type { TerminalTileRestore } from './restore-terminal-tiles';

/**
 * Places `desktop` among `tabs` by the backend's sortOrder — before the first tab whose order is
 * greater, else last. A tab with no known order was created locally this session, which the
 * backend numbers after everything it already had, so it counts as greater than any recorded
 * order: a desktop detached before it was created comes back in front of it.
 */
export function insertBySortOrder(tabs: Desktop[], desktop: Desktop): Desktop[] {
  const order = desktop.sortOrder;
  if (order === undefined) return [...tabs, desktop];
  const idx = tabs.findIndex((t) => t.sortOrder === undefined || t.sortOrder > order);
  if (idx === -1) return [...tabs, desktop];
  return [...tabs.slice(0, idx), desktop, ...tabs.slice(idx)];
}

/** A recorded argv, only when it is a non-empty list of strings. */
function recordedArgv(value: unknown): string[] | null {
  return Array.isArray(value) && value.length > 0 && value.every((v) => typeof v === 'string') ? [...value] : null;
}

export function createLayoutRestore(deps: RestoreDeps, { recordedByDesktop, detached, agents, tiles, connectProcess, rebindWarm }: {
  recordedByDesktop: RecordedByDesktop; detached: DetachedDesktops; agents: AgentRestore; tiles: TerminalTileRestore;
  connectProcess(desktopId: string, processId: string, transcriptClaimed: Set<string>): Promise<string | null>;
  rebindWarm(desktopId: string, bindings: Map<string, DetachedProcessBinding>): void;
}) {
  const { ctx } = deps;
  const { noteListed, takeWarmBindings } = detached;
  const { agentRecordsOf, reattachAgentsWarm, reportUnrestorableAgents } = agents;
  const { bringBackDesktopPty } = tiles;

  /**
   * @param only When set, renders ONE desktop (a `desktop:reattached` reply) into the existing
   * tab set instead of replacing it: the other tabs keep their live sessions, the Detached list
   * loses only that entry, and the re-bootstrap below runs for that desktop alone — or not at
   * all, when this page still holds the desktop's live state from detaching it.
   */
  function renderRestoredLayout(
    restorePayload: { desktops: any[] },
    opts: { only?: string; activate?: boolean } = {}
  ) {
    if (!restorePayload.desktops || restorePayload.desktops.length === 0) return;
    const only = opts.only;
    // A desktop another client made or reattached (desktop.changed) opens as a tab WITHOUT taking
    // the window over: the user may be typing in another one (process-model DESIGN decision 4).
    const activate = opts.activate ?? true;
    if (only && !restorePayload.desktops.some((d: any) => d.id === only)) return;

    const seenDesktopIds = new Set<string>();
    const seenProcessIds = new Set<string>();
    let activeId: string | null = null;

    const allDesktops = restorePayload.desktops.filter((d: any) => {
      if (seenDesktopIds.has(d.id)) return false;
      seenDesktopIds.add(d.id);
      return true;
    });

    // Detached desktops are still returned by the layout — they keep every process, attachment
    // and layout row they had — but they are not tabs. They are the reconnect list, and their
    // sessions go on running in the daemon until someone shuts them down.
    const uniqueDesktops = allDesktops.filter((d: any) => !d.detachedAt);

    /**
     * Rewrites the Detached list for this render. Called from INSIDE the flushSync that writes
     * the tabs, because the two writes are one transition: `flushSync` flushes the effects
     * already queued before it runs its callback, so removing the Detached entry first left the
     * desktop in NEITHER list for one flush — which the OverlayManager reads as "shut down" and
     * answers by closing the desktop's chats and dropping its overlay. The tab then came back
     * without its /claude chat. `core.reattachDesktop` avoids the same gap across the round trip
     * by keeping the entry marked pending; this closes it across the render.
     */
    function applyDetachedList() {
      if (only) {
        // A single reattached desktop: it leaves the Detached list; nothing else there changes.
        // Unless the backend still reports it detached — then it stays, no longer marked pending.
        const isTab = uniqueDesktops.some((d: any) => d.id === only);
        ctx.setDetachedDesktops(
          isTab
            ? ctx.getDetachedDesktops().filter((d) => d.id !== only)
            : ctx.getDetachedDesktops().map((d) => (d.id === only ? { ...d, reattaching: false } : d))
        );
        return;
      }
      ctx.setDetachedDesktops(
        allDesktops
          .filter((d: any) => !!d.detachedAt)
          .map((d: any) => ({
            id: d.id,
            name: d.name,
            detachedAt: d.detachedAt as string,
            processCount: Array.isArray(d.processes) ? d.processes.length : 0,
            closeSummary: d.closeSummary ?? null,
            host: d.host ?? null
          }))
      );
    }

    noteListed(allDesktops, only);

    // Warm reattach: this page detached the desktop and still holds its process state, session
    // managers and inline PTY bindings. The tab is rebuilt from the backend's record, but the
    // sessions behind it are rebound, not reconnected, and the attachments are not re-verified
    // — their blocks, panels and overlays never went away.
    const warm = only ? takeWarmBindings(only) : undefined;

    // Each pane's tab group (which tab is in front, which panels it has seen, which pages are folded into it) is
    // read back first: the front is picked below and a folded page is never it, and a pane drawn before its record
    // would take a panel it has seen for a new one.
    for (const d of only ? uniqueDesktops.filter((x: any) => x.id === only) : uniqueDesktops)
      paneTabs.restore(d.id, Array.isArray(d.attachments) ? d.attachments : []);

    let renderedOnly = false;
    // flushSync: renderRestoredLayout runs inside the `desktop:restored` WS handler, so the
    // restored layout + active-desktop selection must paint now rather than on next interaction.
    flushSync(() => {
      applyDetachedList();
      // With `only`, the payload may hold the host's WHOLE list (desktop-sync's `remote.open`
      // passes every row a `desktop.changed` carried), so render that one desktop and nothing
      // else. Rendering them all and inserting `rendered[0]` put an already-open desktop into the
      // tab list a second time — a duplicate key in every `{#each desktops}`, which Svelte's
      // production build does not detect and answers by corrupting the list: after "Replace all"
      // the rail and the window both failed with "Cannot read properties of undefined ('prev')".
      const toRender = only ? uniqueDesktops.filter((d: any) => d.id === only) : uniqueDesktops;
      const rendered = toRender.map((d: any) => {
        if (d.isActive) activeId = d.id;

        let foregroundId: string | null = null;
        let agentFront: string | null = null;
        // The CLI's machine shells are never tabs: the console store connects them, and their commands land in
        // the CLI's list (docs/features/cli.md). A daemon from before that rule lists other shells beside the CLI;
        // they join it here (below, once the CLI is a process of this page).
        const machineShells = (d.processes ?? []).filter((p: any) => p.role === 'machine-shell');
        const consoles = (d.processes ?? []).filter((p: any) => p.type === 'powershell' && p.role !== 'machine-shell');
        const cliRow = consoles.find((p: any) => p.role === 'cli') ?? consoles[0];
        const extras = new Set(consoles.filter((p: any) => p !== cliRow));
        for (const p of d.processes ?? []) if (p.role === 'cli' && p.console) consoleStore.applyRow(p.id, p.console);
        if (machineShells.length > 0) consoleStore.restoreShells(machineShells);
        const processes = d.processes
          .filter((p: any) => p.role !== 'machine-shell' && !extras.has(p))
          .filter((p: any) => {
            if (seenProcessIds.has(p.id)) return false;
            seenProcessIds.add(p.id);
            return true;
          })
          .map((p: any) => {
            // A desktop-level PTY process is rendered detached, never marked exited and never
            // removed here. One that carries its daemon linkage (`daemonProcessId`, the daemon
            // instance that owned it, the session key it was spawned under) is VERIFIED below
            // against that daemon, exactly like an inline PTY: alive → reattached, exited on the
            // same daemon → forgotten, lost to a restart → kept and reported. A record written
            // before that linkage existed has nothing to ask the daemon with, so it stays an
            // inert detached tile — "could not verify" is not "gone", and deleting it on every
            // reload was a failed reattach deleting state. The user's close removes that row.
            const isPty = p.type === 'pty';
            // An agent process is the view of a chat: nothing to connect, verify or spawn. It is
            // running from the start, and the chat restore reopens INTO it by `agentChatId`
            // (overlay-manager applyAgentRestore) — until then its pane says the chat is not
            // attached. It never takes the foreground here: the foreground is restore's anchor for
            // agent records nobody else can claim, and a chat connects no session to claim them with.
            // A browser panel is the view of a page: nothing to connect or verify. Its page loads
            // from the row's command (its address) below; like a chat it never takes the
            // foreground here, and takes the front back once its page is up.
            if (p.type === 'browser') {
              if (p.isForeground) agentFront = p.id;
              return {
                id: p.id, sessionId: undefined, type: 'browser' as const,
                name: p.name, ...(p.nameSource === 'user' || p.nameSource === 'auto' ? { nameSource: p.nameSource } : {}), command: p.command ?? '', state: 'running' as const,
                startedAt: new Date().toISOString()
              } satisfies DesktopProcess;
            }
            // A viewer panel is the view of a file on its owner's host: nothing to connect. It reads
            // its file once mounted (OverlayStack), through the owner the row's session key names.
            if (p.type === 'viewer') {
              if (p.isForeground) agentFront = p.id;
              return {
                id: p.id, sessionId: undefined, type: 'viewer' as const,
                name: p.name, ...(p.nameSource === 'user' || p.nameSource === 'auto' ? { nameSource: p.nameSource } : {}), command: p.command ?? '', state: 'running' as const,
                startedAt: new Date().toISOString(),
                ...(p.sessionKey ? { viewerOwnerProcessId: p.sessionKey as string } : {}),
                // The host the file is on: what the viewer reads through when its owner is gone.
                ...(p.sourceKind && p.sourceKind !== 'local' && p.sourceUri
                  ? { viewerHost: { kind: p.sourceKind as SourceKind, uri: p.sourceUri as string } } : {})
              } satisfies DesktopProcess;
            }
            // A peeled-out panel is the view of a panel its program posted (or a widget panel): nothing to
            // connect or verify. It shows its panel once the panel is listed again, and says so until then.
            if (p.type === 'panel') {
              if (p.isForeground) agentFront = p.id;
              return {
                id: p.id, sessionId: undefined, type: 'panel' as const,
                name: p.name, ...(p.nameSource === 'user' || p.nameSource === 'auto' ? { nameSource: p.nameSource } : {}), command: p.command ?? '', state: 'running' as const,
                startedAt: new Date().toISOString(),
                ...(p.sessionKey ? { panelHostProcessId: p.sessionKey as string } : {})
              } satisfies DesktopProcess;
            }
            if (p.type === 'agent') {
              if (p.isForeground) agentFront = p.id;
              return {
                id: p.id, sessionId: undefined, type: 'agent' as const,
                name: p.name, ...(p.nameSource === 'user' || p.nameSource === 'auto' ? { nameSource: p.nameSource } : {}), command: p.command, state: 'running' as const,
                startedAt: new Date().toISOString(),
                ...(p.command === 'acp' || p.command === 'copilot' || p.command === 'claude'
                  ? { agentKind: p.command as 'acp' | 'copilot' | 'claude' } : {}),
                ...(p.sessionKey ? { agentChatId: p.sessionKey as string } : {})
              } satisfies DesktopProcess;
            }
            // A PTY tile the daemon can be asked about keeps the foreground it had: it is about
            // to be verified and, if alive, reattached in place. So does one created but never
            // spawned (args recorded, no daemon process yet): it is about to be spawned. Only an
            // inert legacy tile yields the foreground to a process that will actually connect.
            if (p.isForeground && (!isPty || p.daemonProcessId || Array.isArray(p.args) || Array.isArray(p.waiting))) foregroundId = p.id;
            return {
              id: p.id, sessionId: undefined, type: p.type,
              ...(p.role === 'cli' ? { cliRole: 'cli' as const } : {}),
              ...(p.role === 'cli' && p.console ? { console: p.console } : {}),
              name: p.name, ...(p.nameSource === 'user' || p.nameSource === 'auto' ? { nameSource: p.nameSource } : {}), command: p.command, state: 'detached' as const,
              sessionManagerId: undefined,
              connectionProfileId: p.connectionProfileId,
              source: p.sourceKind
                ? { kind: p.sourceKind, uri: p.sourceUri ?? undefined, cwd: p.cwd ?? undefined }
                : undefined,
              startedAt: new Date().toISOString(), pid: undefined,
              // The argv the tile was started with — a restart relaunches exactly this.
              // Its presence (even `[]`) is also what marks a tile created by this build: a legacy
              // pre-linkage row has null args, and nothing to spawn or verify.
              ...(isPty && Array.isArray(p.args) ? { args: p.args as string[] } : {}),
              // A layout's command that waits for the user's Start (WaitingTile): without args nothing spawns it.
              ...(isPty && !Array.isArray(p.args) && Array.isArray(p.waiting) ? { waiting: p.waiting as string[] } : {}),
              // Where the tile was started (persisted as the row's cwd), for a restart to spawn in.
              ...(isPty && typeof p.cwd === 'string' && p.cwd ? { startCwd: p.cwd as string } : {}),
              // The session-manager key the process connects under, when it is not the process's
              // own id: a PTY tile's spawn key, or the manager a PowerShell tab was attached to by an
              // earlier version — without it a reload reconnects that tab under its own id and the
              // daemon builds a fresh runspace in place of the one it had.
              ...(p.sessionKey ? { sessionKey: p.sessionKey as string } : {}),
              ...(isPty && p.daemonProcessId
                ? {
                    daemonProcessId: p.daemonProcessId as string,
                    daemonInstanceId: (p.daemonInstanceId ?? undefined) as string | undefined
                  }
                : {}),
              // A read-only terminal, by the daemon's tag on the row: its loss offers no Restart.
              ...(isPty && isReadonlyRow(p.tags) ? { readonly: true } : {}),
              // Where it was last seen working: its project while its host cannot be reached.
              ...(parsePlace(p.place) ? { lastPlace: parsePlace(p.place) } : {})
            };
          });

        const live = processes;
        const cli = extras.size > 0 ? live.find((p: any) => p.id === cliRow.id) : undefined;
        if (cli) for (const row of extras) void consoleStore.adoptExtra(cli as DesktopProcess, row as ShellRow);

        const processIds = new Set(live.map((p: any) => p.id));
        if (foregroundId && !processIds.has(foregroundId)) foregroundId = null;
        // Prefer a process that will actually connect; an unverifiable PTY tile is foreground
        // only when it is all the desktop has.
        // Never a docked one while an undocked one can take it: a front docked with no window open
        // (`bctl desktop dock`) is still the recorded front. A chat or a page is not put in front
        // here (see above); it is noted, and takes the front when it is up.
        // The rows' own placement: the dock store hears of it after this render.
        const placedAs = new Map<string, string | undefined>((d.processes ?? []).map((p: any) => [p.id, p.placement?.kind]));
        const isDocked = (id: string) => (placedAs.get(id) ? placedAs.get(id) === 'drawer' : dockStore.isDocked(d.id, id));
        // A page folded into a pane is that pane's tab, not a process in front of anything: its pane takes the front.
        const paneOf = (id: string | null) => {
          const host = id ? paneTabs.foldedHostOf(d.id, id) : null;
          return host && processIds.has(host) ? host : null;
        };
        const hostOfFront = paneOf(agentFront) ?? paneOf(foregroundId);
        if (hostOfFront) {
          agentFront = null;
          foregroundId = hostOfFront;
        }
        if (!foregroundId || isDocked(foregroundId)) {
          const undocked = live.filter((p: any) => !isDocked(p.id) && !paneOf(p.id));
          const next = fallbackForegroundProcessId(undocked.filter((p: any) => !isViewProcess(p)), isDocked);
          if (!next && !agentFront) agentFront = undocked[0]?.id ?? null;
          foregroundId = next ?? foregroundId ?? fallbackForegroundProcessId(live, isDocked);
        }
        // The chat comes back to the front once it is reopened into its row (overlay-manager).
        if (agentFront) agentProcesses.noteRestoredFront(d.id, agentFront, foregroundId);

        return {
          id: d.id, name: d.name,
          sortOrder: typeof d.sortOrder === 'number' ? d.sortOrder : undefined,
          foregroundProcessId: foregroundId,
          createdAt: d.createdAt ?? new Date().toISOString(),
          // The daemon's stored home machine (Decision 3); absent from an older daemon.
          homeHostKey: typeof d.homeHostKey === 'string' ? d.homeHostKey : null,
          processes: live, outputStream: []
        } satisfies Desktop;
      });
      if (only) {
        // The reattached desktop goes where a reload would put it — at its sortOrder among the
        // tabs already open — not at the end. And it is only activated if it actually rendered:
        // a reply naming a desktop the backend still reports detached renders nothing, and
        // activating an id that is not a tab leaves the window on a desktop nobody can see.
        const others = ctx.getDesktops().filter((d) => d.id !== only);
        ctx.setDesktops(rendered.length > 0 ? insertBySortOrder(others, rendered[0]) : others);
        if (rendered.length > 0 && activate) {
          ctx.setActiveDesktopId(only);
          renderedOnly = true;
        }
        return;
      }
      const before = ctx.getDesktops().flatMap((d) => d.processes.map((p) => p.id));
      ctx.setDesktops(rendered);
      const after = new Set(rendered.flatMap((d) => d.processes.map((p: { id: string }) => p.id)));
      console.debug(`[restore] rendered ${rendered.length} desktop(s); replaced processes not in the layout: ` +
        `${before.filter((id) => !after.has(id)).join(',') || 'none'}`);

      // On restore, prefer the persisted active desktop when it actually has processes
      // — that preserves the user's last-active choice in the common case. Only redirect
      // when the persisted active is genuinely empty: a prior session frequently leaves a
      // freshly created, still-empty desktop as the persisted active one, and reopening
      // into that blank desktop is jarring. Fall back to the first non-empty desktop, then
      // the persisted active, then the first desktop, so we always land somewhere valid.
      const firstNonEmpty = rendered.find((d) => d.processes.length > 0);
      const activeDesktop = rendered.find((d) => d.id === activeId);
      ctx.setActiveDesktopId(
        (activeDesktop && activeDesktop.processes.length > 0 ? activeId : null)
        ?? firstNonEmpty?.id ?? activeId ?? rendered[0]?.id ?? null);
    });

    // The backend's active flag has to follow: the reply does not make the reattached desktop
    // active on the host, and a reload lands on whichever desktop the backend last recorded.
    if (renderedOnly) send('desktop:setActive', { id: only });

    // Where each process sits is the daemon's (its placement); a row placed before that existed
    // carries none and leaves the window's own dock record alone.
    for (const d of uniqueDesktops) {
      if (only && d.id !== only) continue;
      dockStore.applyDockColumns(d.id, d.dockColumns);
      for (const p of d.processes ?? []) dockStore.applyPlacement(d.id, p.id, p.placement?.kind, p.placement?.column ?? null);
    }
    // Detached desktops too: the dock record's one-time move needs every row its owner holds.
    dockStore.desktopsListed(only ? allDesktops.filter((d: any) => d.id === only) : allDesktops);

    if (warm) {
      rebindWarm(only!, warm);
      reattachAgentsWarm(only!, uniqueDesktops.find((d: any) => d.id === only), warm);
      return;
    }

    // Inline PTY sessions the backend recorded for each desktop, keyed by desktop id.
    // The backend returns ONE attachment list per desktop, discriminated by kind. Partitioning it
    // happens here, once, because each kind is brought back a different way: a PTY is reattached
    // in the process id-space, an agent chat through acp:attach, a widget panel by re-binding it
    // to whatever session its owning process ends up with. That dispatch is restore's job — the
    // renderer never sees a kind.
    const recordedPtys = new Map<string, RecordedPtySession[]>();
    const recordedAgents = new Map<string, RecordedAgentSession[]>();

    // The daemon's console history is per SESSION MANAGER, and on a remote host several tabs can
    // share one. The first process to claim a manager's transcript gets it; giving it to every
    // sharer would render the same history on each of their tabs. (Local restore reuses the
    // process id as the session key, so there the claim is always unique.)
    const transcriptClaimed = new Set<string>();

    const targets = only ? uniqueDesktops.filter((d: any) => d.id === only) : uniqueDesktops;
    // A browser panel is an address: nothing to verify, nothing that can be "gone". Its page loads
    // from its process row (the command is its address); a panel the user left in front comes back
    // in front once its page is up — the rule a chat follows.
    for (const d of targets) restoreBrowserPages(d.id);
    for (const d of targets) {
      const attachments: DesktopAttachmentWire[] = Array.isArray(d.attachments) ? d.attachments : [];
      if (attachments.length === 0) continue;

      const ptys = attachments
        .filter((a) => (a.kind ?? 'pty') === 'pty')
        .map((a) => ({
          sessionId: a.id,
          command: a.command ?? '',
          ownerProcessId: a.ownerProcessId,
          daemonInstanceId: a.daemonInstanceId,
          // Where the process was started (recorded with it), so a restart can spawn there.
          cwd: typeof a.payload?.cwd === 'string' ? a.payload.cwd : null,
          argv: recordedArgv(a.payload?.argv)
        }));
      if (ptys.length > 0) recordedPtys.set(d.id, ptys);

      // Held until the desktop's session manager resolves below, because reattaching needs the
      // host the agent runs on — the chat has to be reopened against the same session it was
      // started in, not the default one.
      const agents = agentRecordsOf(attachments);
      if (agents.length > 0) recordedAgents.set(d.id, agents);

      // Widget panels need no liveness check — a binding cannot be "gone", only unresolvable —
      // so they are restored immediately. Panels whose owning process has not reconnected yet
      // come back frozen and are adopted by bindSession once it does.
      widgetPanelStore.restore(d.id, attachments, (ownerProcessId) =>
        ownerProcessId
          ? ctx.getDesktops().flatMap((x) => x.processes).find((x) => x.id === ownerProcessId)?.sessionManagerId
            ?? consoleStore.shellInfo(ownerProcessId)?.sessionManagerId
          : undefined
      );

      // Browser rows from before panels were processes: each becomes one, once.
      browserPanelStore.adoptLegacy(d.id, attachments);

      // The pane layout is a binding over process ids: nothing to verify; a pane whose process
      // did not come back is pruned when the layout is read.
      const panes = attachments.find((a) => a.kind === 'panes');
      if (panes) deps.restorePaneLayout?.(d.id, panes.payload);

      // A task is a binding too (a worktree on a host): restored at once, status re-derived, and a
      // worktree that has vanished comes back marked missing rather than dropped. Each task waits
      // for ITS owner (or a same-host adopter) to connect — `bindOwner` below — and never takes
      // whichever process on the desktop happens to have a session: that was another host's.
      // The console's other machines are no processes of the desktop, but their shells own tasks too.
      const rows = ctx.getDesktops().find((x) => x.id === d.id)?.processes ?? [];
      taskStore.restore(d.id, attachments, [...rows, ...rows.flatMap((p) =>
        consoleStore.machineShellsOf(p.id).map((s) => ({ id: s.processId, sessionManagerId: s.sessionManagerId })))]);

      // The panel is a binding too (a host and a notice id): restored at once, the notice
      // re-read from the notices store, and one no longer posted comes back marked gone.
      noticeColumn.restore(d.id, attachments);

      // The agent detail view's choices (carousel collapsed, terminals left un-stretched): a binding too.
      agentDetail.restore(d.id, attachments);

      // Which panel each folder panel opens its files in: a binding over two viewer processes.
      viewerFolderLinks.restore(d.id, attachments, ctx.getDesktops().find((x) => x.id === d.id)?.processes ?? []);

      // Which browser panel shows a served HTML page through which static server: the server ends with it.
      servedPageLinks.restore(d.id, attachments, ctx.getDesktops().find((x) => x.id === d.id)?.processes ?? []);

       // Editors carry a durable owner as well as the path and draft. They queue immediately;
       // the editor waits for that process's session instead of using whichever tab is focused.
       // Viewers also queue immediately for the
      // OverlayManager. A record with no path is malformed and dropped.
      const overlayRestores = attachments
        .filter((a): a is DesktopAttachmentWire & { kind: 'editor' | 'viewer' } =>
          a.kind === 'editor' || a.kind === 'viewer')
        .flatMap((a) => {
          const path = typeof a.payload?.path === 'string' ? a.payload.path : null;
          if (!path) return [];
          const draft = a.kind === 'editor' && typeof a.payload?.draft === 'string'
            ? a.payload.draft : undefined;
          // The editor's pinned file: a draft is restored against the absolute path and version
          // it was made on, never against what its (possibly relative) path names today.
          const identity = a.kind === 'editor' ? identityFromPayload(a.payload) : undefined;
          const round = a.kind === 'editor' && a.payload?.round && typeof a.payload.round === 'object'
            ? a.payload.round : undefined;
          const kept = a.kind === 'editor' && a.payload?.kept === true && draft !== undefined;
          return [{
            kind: a.kind, path, draft, ownerProcessId: a.ownerProcessId,
            ...(identity ? { identity } : {}),
            ...(round ? { round } : {}),
            ...(kept ? { kept: true, attachmentId: a.id } : {})
          } satisfies PendingOverlayRestore];
        });
      if (overlayRestores.length > 0) deps.queueOverlayRestores(d.id, overlayRestores);
    }

    const tabs = ctx.getDesktops();
    for (const desktop of (only ? tabs.filter((d) => d.id === only) : tabs)) {
      // Kept past the render so a reconnect can re-verify this desktop without re-bootstrapping.
      recordedByDesktop.set(desktop.id, {
        ptys: recordedPtys.get(desktop.id) ?? [],
        agents: recordedAgents.get(desktop.id) ?? []
      });

      for (const p of desktop.processes) {
        ctx.initProcessState(p.id);
        if (p.state !== 'detached') continue;
        // See the render above: a desktop-level PTY is verified against its own daemon process
        // when its record names one, spawned when it was created and never started, and
        // otherwise (a legacy record) has nothing to connect to.
        if (p.type === 'pty') {
          bringBackDesktopPty(desktop.id, p.id);
          continue;
        }
        // Through the context, inside a flushSync, like every other write here. Mutating the
        // $state proxy in place left the process rendering as `detached` until the connect's
        // `.then` reassigned it — imperceptible on a warm local connect, seconds on a cold SSH
        // one, and invisible to the rule that requires the write to paint from a WS handler.
        flushSync(() => {
          ctx.updateProcess(desktop.id, p.id, (pr) => ({ ...pr, state: 'running' }));
        });
        connectProcess(desktop.id, p.id, transcriptClaimed);
      }

      // Every process has now claimed what it can. Anything left is a record no one can bring
      // back this reload: report it rather than let it vanish.
      reportUnrestorableAgents(desktop, recordedAgents.get(desktop.id));
    }
  }

  /** Loads the page of every browser panel process a restored desktop holds. */
  function restoreBrowserPages(desktopId: string): void {
    for (const p of ctx.getDesktops().find((x) => x.id === desktopId)?.processes ?? []) {
      if (p.type === 'viewer' || p.type === 'panel') {
        // A viewer or a peeled-out panel has nothing to load before it can be in front: it says so itself.
        const desktop = ctx.getDesktops().find((x) => x.id === desktopId);
        if (agentProcesses.takeRestoredFront(desktopId, p.id, desktop?.foregroundProcessId ?? null)) {
          flushSync(() => ctx.setForeground(desktopId, p.id));
        }
        continue;
      }
      if (p.type !== 'browser') continue;
      void browserPanelStore.restore(p.id, p.command).then((page) => {
        const desktop = ctx.getDesktops().find((x) => x.id === desktopId);
        if (page && agentProcesses.takeRestoredFront(desktopId, p.id, desktop?.foregroundProcessId ?? null)) {
          flushSync(() => ctx.setForeground(desktopId, p.id));
        }
      });
    }
  }

  return { renderRestoredLayout };
}
