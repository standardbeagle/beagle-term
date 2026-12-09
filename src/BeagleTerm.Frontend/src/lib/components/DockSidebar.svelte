<script lang="ts">
  import { hostLabelOf, hostTitleOf } from '$lib/utils/host-name';
  /**
   * The right rail: everything running out of the way. Docked processes as cards, then the
   * desktop's tasks, background commands and PowerShell jobs, with the notification drawer on top.
   * An agent chat is a process, so a docked one is a card like any other. It replaced a second
   * right-hand panel ("Background Tasks") that listed the same kind of thing under another name —
   * see dock.svelte.ts.
   *
   * The background sections stay MOUNTED while the rail is hidden or collapsed: the job and
   * background-command lists hold their own subscriptions, and unmounting them would lose a job
   * that started while the rail was put away. Hidden is CSS, never `{#if}`.
   *
   * Mirrors {@link DesktopSidebar} on purpose — same card shape, same collapse behaviour, same
   * drag-to-resize with double-click to reset — because the two rails answer the same question
   * at two scales ("which workspace" on the left, "which process in it" on the right), and a
   * user should not have to learn two interaction models for one idea.
   *
   * `<aside>` rather than `<nav>`: the left rail is the app's primary navigation and owns that
   * landmark. This is complementary content about the active desktop.
   *
   * Note it is scoped to the ACTIVE desktop. Docking is per desktop, so switching tabs swaps
   * the rail's contents; a process docked on one desktop never appears under another.
   */
  import type { Desktop, DesktopProcess } from '$lib/types/desktop';
  import { ptyFillRequest } from '$lib/stores/pty-fill-request.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import {
    dockStore,
    DOCK_COLLAPSED_WIDTH,
    DOCK_MIN_WIDTH
  } from '$lib/stores/dock.svelte';
  import DockCard from './DockCard.svelte';
  import SortableList from './SortableList.svelte';
  import TaskPanel from './TaskPanel.svelte';
  import BackgroundProcessList from './BackgroundProcessList.svelte';
  import BackgroundJobList from './BackgroundJobList.svelte';
  import { taskStore } from '$lib/stores/tasks.svelte';
  import { clearActionFor } from '$lib/stores/process-clear';
  import { endProcess } from '$lib/stores/process-close';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import StateRing from './StateRing.svelte';
  import { readonlyTerminals } from '$lib/stores/readonly-terminals.svelte';
  import { FEED_ENDED_EVIDENCE } from '$lib/utils/readonly-terminal';
  import { unplacedStore, unplacedLabel, type UnplacedHost, type UnplacedProcess } from '$lib/stores/unplaced.svelte';
  import { fleetLeaseStore, fleetHolderLabel, fleetAge, leaseReleaseQuestion, type FleetLease } from '$lib/stores/fleet-leases.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { fleetAllocationStore, fleetPanel } from '$lib/stores/fleet-allocation.svelte';
  import FleetDockLines from './fleet/FleetDockLines.svelte';
  import ProjectDockLines from './project/ProjectDockLines.svelte';
  import { projectSummaryStore, projectPanel } from '$lib/stores/project-summary.svelte';
  import { send } from '$lib/stores/messages';
  import { processActivityState } from '$lib/utils/process-activity-state';
  import type { DaemonActivity } from '$lib/stores/process-activity.svelte';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { entrySelection, moveSelection, selectionAfterRemoval } from '$lib/utils/dock-nav';
  import { tick, untrack } from 'svelte';
  import { processDrag } from '$lib/stores/process-drag-live';
  import { dropIndex } from '$lib/utils/drag-sort';

  // The desktop's chats, for the cards of its agent processes.
  const overlayManager = getOverlayManager();

  interface Props {
    desktop: Desktop;
    onForeground: (processId: string) => void;
    /** Esc on a docked card: the keyboard goes back to where it was before the dock (App). */
    onLeave?: () => void;
  }

  let { desktop, onForeground, onLeave }: Props = $props();

  /**
   * A card's click (or Enter, or its ↗): the process leaves the dock, drops in at the END of the
   * desktop's process list and comes to the front — bringing a docked process to the front is
   * what undocks it (process-state.svelte.ts foregroundProcess; the daemon moves its row to the
   * end). A suspended one is resumed (`fg`) on the way. A terminal takes the whole content area:
   * the card was a glance at it, and asking to see it means the terminal, not one block among a
   * transcript.
   *
   * A terminal tile goes back INTO the main panel instead when a shell there can hold it
   * (inline-pty-dock.ts mergeTile): undocking returns it to where it was, not to a tab of its own.
   */
  function undockToFront(proc: DesktopProcess) {
    // The keyboard follows the process to the front; Esc has nothing to go back to any more.
    dockStore.rememberReturn(null);
    if (proc.type === 'pty' && desktopStore.canMergeTerminal(desktop.id, proc.id)) {
      // The card goes with the tile (the reconcile below drops ids no process has). It comes back
      // as an ordinary block in the transcript, not filling the view, and takes the keyboard: the
      // user asked to see it.
      const merged = desktopStore.mergeTerminal(desktop.id, proc.id);
      if (merged.ok) {
        centerFocus.giveToAttach(desktop.id, merged.daemonProcessId);
        return;
      }
    }
    if (proc.type === 'pty') ptyFillRequest.request(desktop.id, proc.id);
    onForeground(proc.id);
    // Undocked even when the foreground could not take it (it was already in front, docked as a
    // desktop's only process): a click on a card always empties that card.
    if (dockStore.isDocked(desktop.id, proc.id)) dockStore.undock(desktop.id, proc.id);
  }

  let resizing = $state(false);
  let stopDrag: (() => void) | null = null;

  let processListRef: ReturnType<typeof BackgroundProcessList> | undefined;
  let jobListRef: ReturnType<typeof BackgroundJobList> | undefined;

  /** Which background card is expanded; the lists share it so one opens at a time. */
  let expandedSection = $state<string | null>(null);
  let processRunning = $state(0);
  let processTotal = $state(0);
  let jobRunning = $state(0);
  let jobTotal = $state(0);

  /** A docked card's × (process-clear.ts): a docked pane is never on screen, so its tombstones'
   * own Dismiss was unreachable and a "session lost" card could not be got rid of at all. */
  function clearFor(processId: string): { onClear?: () => void; clearLabel?: string } {
    const action = clearActionFor(desktop.id, processId);
    return action ? { onClear: action.run, clearLabel: action.label } : {};
  }

  /** The × for a running card: the one Close (process-close.ts), which asks first when it ends running work. */
  function shutDown(proc: DesktopProcess) {
    endProcess(desktop.id, proc.id);
  }

  // Terminals running on a connected host that no desktop shows (unplaced.svelte.ts). Listed under
  // the ACTIVE desktop's dock, because they belong to none: "never fully leaves the UI".
  $effect(() => unplacedStore.start());
  const unplacedHosts = $derived(unplacedStore.hosts);
  const unplacedCount = $derived(unplacedStore.count);

  // Leases on shared machines (fleet-leases.svelte.ts): who holds or waits for which, and the
  // user's Release. The table is the local daemon's; this only draws it.
  $effect(() => fleetLeaseStore.start());
  const fleetLeases = $derived(fleetLeaseStore.leases);
  let fleetNow = $state(Date.now());
  $effect(() => {
    if (fleetLeases.length === 0) return;
    const t = setInterval(() => { fleetNow = Date.now(); }, 15_000);
    return () => clearInterval(t);
  });

  // The fleet, one line per host (FleetDockLines), and the way into the Fleet panel. Shown once the
  // daemon has answered: an older one has no `fleet.allocation`, and an entry that opens an empty panel is noise.
  $effect(() => fleetAllocationStore.start());

  // The mini project view (ProjectDockLines): each host's project.summary, merged. A line opens the
  // project's detail panel. Shown once some host has a project with something in it.
  $effect(() => projectSummaryStore.start());
  const dockProjects = $derived(projectSummaryStore.projects);

  async function releaseLease(l: FleetLease) {
    if (!confirm(leaseReleaseQuestion(l))) return;
    const refused = await fleetLeaseStore.release(l.id);
    if (refused) alert(refused);
  }

  /** The window's session manager for a terminal, when it is connected to it. */
  function managerOf(p: UnplacedProcess) {
    return sessionManagerStore.getSessionManager(p.sessionManagerId);
  }

  /**
   * Whether the window can reach a terminal to show or end it. A request names its session
   * manager, and one the window does not know is routed to this computer's daemon — right for a
   * terminal here (a `beaglectl op start` one, in the CLI's own session), never for another host's.
   */
  function canReach(p: UnplacedProcess, host: UnplacedHost) {
    return host.uri === null || !!managerOf(p);
  }

  function unplacedRing(p: UnplacedProcess) {
    const daemon = (['needs-input', 'working', 'idle'].includes(p.state) ? p.state : 'unknown') as DaemonActivity;
    return processActivityState({ isAgent: false, exited: false, daemon, suspended: false, executing: false });
  }

  function showHere(p: UnplacedProcess, host: UnplacedHost) {
    if (!canReach(p, host)) return;
    const sm = managerOf(p);
    // On its own host, the way a session's own terminals are (process-state.svelte.ts).
    const source: DesktopProcess['source'] = sm?.connectionKind && sm.connectionKind !== 'local' && sm.connectionUri
      ? { kind: sm.connectionKind, uri: sm.connectionUri } : undefined;
    // Into this desktop's main panel when a shell there runs in its session; a tile otherwise.
    if (!p.readonly && desktopStore.showTerminalInline(desktop.id, {
      processId: p.processId, sessionManagerId: p.sessionManagerId, command: p.command, args: p.args ?? []
    })) {
      unplacedStore.forget(p.processId);
      return;
    }
    const shown = desktopStore.adoptTerminal(desktop.id, {
      processId: p.processId, sessionManagerId: p.sessionManagerId, command: p.command,
      args: p.args ?? [], title: p.title ?? null, ...(p.readonly ? { readonly: true } : {})
    }, source);
    if (shown && p.readonly) readonlyTerminals.note(p.processId, p.evidence === FEED_ENDED_EVIDENCE);
    if (shown) unplacedStore.forget(p.processId);
  }

  function endUnplaced(p: UnplacedProcess, host: UnplacedHost) {
    if (!canReach(p, host)) return;
    const where = host.label ?? (host.uri ? host.key : 'this computer');
    if (!confirm(`End "${unplacedLabel(p)}" on ${where}? This stops what it is running.`)) return;
    send('process:kill', { processId: p.processId, sessionManagerId: p.sessionManagerId });
    unplacedStore.forget(p.processId);
  }

  const taskCount = $derived(taskStore.tasksFor(desktop.id).length);
  const dockedIds = $derived(dockStore.dockedFor(desktop.id));

  /**
   * Resolve ids to live processes, dropping any that no longer exist. Rendering is driven by
   * the DESKTOP's process list rather than by the stored ids alone, so a stale id can never
   * render an empty card — the store is reconciled separately, and this stays correct even
   * before that runs.
   */
  const dockedProcesses = $derived(
    dockedIds
      .map((id) => desktop.processes.find((p) => p.id === id))
      .filter((p): p is NonNullable<typeof p> => p !== undefined)
  );

  // --- The dock's key context (keybindings.svelte.ts `dock`, entered with Ctrl+Shift+F) ---
  let asideEl = $state<HTMLElement | null>(null);
  /** The card the keyboard is on. Per view: a desktop switch starts again from the entry card. */
  let selectedId = $state<string | null>(null);
  const cardIds = $derived(dockedProcesses.map((p) => p.id));
  /** The one card Tab lands on (roving tabindex). */
  const tabStop = $derived(
    selectedId && cardIds.includes(selectedId) ? selectedId : entrySelection(cardIds, dockStore.lastDockedFor(desktop.id))
  );

  function cardEl(id: string): HTMLElement | null {
    return asideEl?.querySelector<HTMLElement>(`.dock-card[data-process-id="${CSS.escape(id)}"]`) ?? null;
  }

  function focusCard(id: string) {
    selectedId = id;
    void tick().then(() => cardEl(id)?.focus());
  }

  // Ctrl+Shift+F (App focusDock → dockStore.requestFocus): put the keyboard on the asked card. A
  // request is acted on once, and only by the dock showing its desktop.
  let handledFocusSeq = 0;
  $effect(() => {
    const req = dockStore.focusRequest;
    if (!req || req.seq === handledFocusSeq || req.desktopId !== desktop.id) return;
    handledFocusSeq = req.seq;
    untrack(() => focusCard(req.processId));
  });

  /** Delete on a card: what its × does — clear what is gone, else shut it down (asks first). */
  async function removeFromKeyboard(proc: DesktopProcess) {
    const after = selectionAfterRemoval(cardIds, proc.id);
    const action = clearActionFor(desktop.id, proc.id);
    if (action) action.run();
    else shutDown(proc);
    await tick();
    if (desktop.processes.some((p) => p.id === proc.id) && dockStore.isDocked(desktop.id, proc.id)) {
      focusCard(proc.id); // declined, or still closing: stay on it
    } else if (after) {
      focusCard(after);
    } else {
      onLeave?.();
    }
  }

  function onDockKey(e: KeyboardEvent) {
    // The card's own Enter/Space (undock) and its Esc-closes-details come first.
    if (e.defaultPrevented) return;
    const target = e.target as HTMLElement | null;
    if (!target?.classList?.contains('dock-card')) return; // a button inside a card keeps its keys
    const action = keybindingsStore.matchDockAction(e);
    const proc = dockedProcesses.find((p) => p.id === target.dataset.processId);
    if (!action || !proc) return;
    e.preventDefault();
    e.stopPropagation();
    switch (action) {
      case 'dock:undock': undockToFront(proc); break;
      case 'dock:shutdown': void removeFromKeyboard(proc); break;
      case 'dock:leave': onLeave?.(); break;
      default: {
        const next = moveSelection(cardIds, proc.id, action);
        if (next) focusCard(next);
      }
    }
  }

  function onDockFocusIn(e: FocusEvent) {
    const target = e.target as HTMLElement | null;
    const id = target?.classList?.contains('dock-card') ? target.dataset.processId : undefined;
    if (id) selectedId = id;
  }

  // Drop ids for processes the desktop no longer has. Done as an effect rather than during
  // render so the store is never written to while deriving what to draw.
  $effect(() => {
    const live = desktop.processes.map((p) => p.id);
    dockStore.reconcile(desktop.id, live);
  });

  /** Background work that is not a docked process: commands and jobs. A docked agent chat is a
   *  docked process, so it is a card above, not a background item. */
  const backgroundCount = $derived(processTotal + jobTotal);
  /** Notifications are not counted: they have the bell, and they are not running work. */
  const contentCount = $derived(dockedProcesses.length + taskCount + backgroundCount + unplacedCount + fleetLeases.length);

  // The store decides visibility from this, and the status bar reads it for its indicator.
  $effect(() => {
    dockStore.setContentCount(contentCount, desktop.id, dockedProcesses.length);
  });

  function stopAll() {
    processListRef?.killAll();
    jobListRef?.stopAll();
  }

  /** Clears finished background commands and jobs. Docked processes — agent chats included —
   *  are left alone: ending one stays its own deliberate act. */
  function clearAll() {
    processListRef?.clearAll();
    jobListRef?.clearAll();
  }

  function handleResizeStart(e: MouseEvent) {
    e.preventDefault();

    // The rail grows LEFTWARD, so a drag toward smaller x makes it wider — the sign is
    // inverted relative to the left sidebar's handle.
    const startX = e.clientX;
    const startWidth = dockStore.width;
    resizing = true;

    function onMove(ev: MouseEvent) {
      const raw = startWidth - (ev.clientX - startX);
      if (raw < DOCK_MIN_WIDTH - 30) {
        // Dragged well past the minimum: treat it as a request to collapse, the same
        // gesture the left sidebar uses.
        dockStore.setCollapsed(true);
        finish();
        return;
      }
      dockStore.setWidth(raw);
    }

    function finish() {
      window.removeEventListener('mousemove', onMove);
      window.removeEventListener('mouseup', finish);
      stopDrag = null;
      resizing = false;
    }

    stopDrag = finish;
    window.addEventListener('mousemove', onMove);
    window.addEventListener('mouseup', finish);
  }

  // --- Dropping a full-size process here (process-drag.svelte.ts) ---------------------------
  // A pane's title, a panel's grip or a rail row carries a process over the dock; a release here
  // docks it through dockProcess (the Ctrl+Shift+D path) at the place it was dropped. Only this
  // desktop's process counts: the dock shows the active desktop.
  let dockedListEl = $state<HTMLElement | null>(null);
  const drop = $derived(processDrag.current?.desktopId === desktop.id ? processDrag.current : null);
  /** Put away, the dock comes out as its strip while a process is in hand, so there is a place to drop it. */
  const dropOnly = $derived(!!drop && !dockStore.visible);
  /** Drawn as the strip: collapsed by choice, put away with docked processes, or out only for a drop. */
  const narrow = $derived(dockStore.collapsed || dropOnly);
  /** The gap the drop lands in, in SortableList's terms (counted among ALL cards). */
  const insertAt = $derived.by(() => {
    if (!drop?.overDock || drop.index === null) return null;
    const others = cardIds.filter((id) => id !== drop.processId);
    const before = others[drop.index];
    return before === undefined ? cardIds.length : cardIds.indexOf(before);
  });

  function within(r: DOMRect | undefined, x: number, y: number): boolean {
    return !!r && r.width > 0 && x >= r.left && x <= r.right && y >= r.top && y <= r.bottom;
  }

  $effect(() => {
    const desktopId = desktop.id;
    return processDrag.registerDock({
      desktopId,
      contains: (x, y) => within(asideEl?.getBoundingClientRect(), x, y),
      indexAt: (y, exceptId) => {
        const mids = [...(dockedListEl?.querySelectorAll<HTMLElement>('[data-sortable-id]') ?? [])]
          .filter((el) => el.dataset.sortableId !== exceptId)
          .map((el) => { const r = el.getBoundingClientRect(); return r.top + r.height / 2; });
        return dropIndex(mids, y);
      }
    });
  });

  /** A docked card carried out over this desktop's content: a release there undocks it, as a click does. */
  function overDesktop(x: number, y: number): boolean {
    if (within(asideEl?.getBoundingClientRect(), x, y)) return false;
    const content = document.querySelector<HTMLElement>(`.desktop-content[data-desktop-id="${CSS.escape(desktop.id)}"]`);
    return within(content?.getBoundingClientRect(), x, y);
  }

  function dropOutside(id: string) {
    const proc = dockedProcesses.find((p) => p.id === id);
    if (proc) undockToFront(proc);
  }

  // A drag still in flight when this unmounts would strand two window listeners.
  $effect(() => () => stopDrag?.());
</script>

<aside
  bind:this={asideEl}
  class="dock-sidebar"
  class:hidden={!dockStore.visible && !drop}
  class:collapsed={narrow}
  class:resizing
  class:drop-ready={!!drop}
  class:drop-only={dropOnly}
  class:drop-target={!!drop?.overDock}
  data-testid="dock-sidebar"
  data-drop-target={drop?.overDock || undefined}
  aria-label={drop ? 'Dock: release to dock this process here' : 'Dock'}
  aria-hidden={!dockStore.visible && !drop}
  style:width="{narrow ? DOCK_COLLAPSED_WIDTH : dockStore.width}px"
>
    {#if !narrow}
      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <div
        class="dock-resize-handle"
        onmousedown={handleResizeStart}
        ondblclick={() => dockStore.resetWidth()}
        title="Drag to resize · double-click to reset"
      ></div>
    {/if}

    <div class="dock-header">
      {#if !narrow}
        <span class="dock-title">Dock</span>
        {#if backgroundCount > 0}
          <button type="button" class="dock-action" onclick={clearAll}
            title="Clear finished background commands and jobs">Clear</button>
          {#if processRunning > 0 || jobRunning > 0}
            <button type="button" class="dock-action" onclick={stopAll}
              title="Stop running background commands and jobs">Stop</button>
          {/if}
        {/if}
      {/if}
      <span class="dock-count" title="{contentCount} on the dock">{contentCount}</span>
      <button
        type="button"
        class="dock-collapse"
        data-testid="dock-collapse"
        title={narrow ? 'Expand the dock' : 'Collapse the dock to a strip'}
        aria-label={narrow ? 'Expand dock' : 'Collapse dock'}
        onclick={() => dockStore.toggleCollapsed()}
      >{narrow ? '«' : '»'}</button>
      {#if !dropOnly}
        <!-- Put the dock away. It stays away — across a reload and whatever arrives — until you ask
             for it: DOCK in the status bar, Ctrl+Shift+F, or docking something yourself. -->
        <button
          type="button"
          class="dock-hide"
          data-testid="dock-hide"
          title="Hide the dock (DOCK in the status bar brings it back)"
          aria-label="Hide dock"
          onclick={() => dockStore.hide()}
        >
          <svg viewBox="0 0 16 16" width="12" height="12" aria-hidden="true" focusable="false">
            <path d="M4 4l8 8M12 4l-8 8" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
          </svg>
        </button>
      {/if}
    </div>

    <div class="dock-cards">
      {#if !narrow}<TaskPanel desktopId={desktop.id} />{/if}
      <!-- Docked cards sort by dragging (the whole card, or its handle) or Alt+Up/Down. The arrows,
           Home/End, Enter, Delete and Esc are the dock's key context (onDockKey). -->
      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <div class="dock-docked" bind:this={dockedListEl} onkeydown={onDockKey} onfocusin={onDockFocusIn}>
      {#if dockedProcesses.length > 0}
        <span class="sr-only" id="dock-keys-{desktop.id}">Arrow keys move between docked processes, Enter brings one back,
          Delete shuts it down, Escape goes back.</span>
      {/if}
      <SortableList
        items={dockedProcesses}
        key={(p) => p.id}
        onReorder={(ids) => dockStore.reorder(desktop.id, ids)}
        showHandle={!narrow}
        handleTestId="dock-drag-handle"
        label="Docked processes"
        outside={overDesktop}
        onDropOutside={dropOutside}
        {insertAt}
      >
        {#snippet item(proc, meta)}
          <DockCard
            process={proc}
            desktopName={desktop.name}
            dragging={meta.dragging}
            isForeground={desktop.foregroundProcessId === proc.id}
            executing={desktopStore.isProcessExecuting(proc.id)}
            hasError={desktopStore.hasProcessError(proc.id)}
            collapsed={narrow}
            tabIndex={proc.id === tabStop ? 0 : -1}
            describedBy="dock-keys-{desktop.id}"
            onUndock={() => undockToFront(proc)}
            {...clearFor(proc.id)}
            onShutdown={() => shutDown(proc)}
            chat={proc.type === 'agent' ? overlayManager?.overlayStates.get(desktop.id)?.chatForProcess(proc.id) : undefined}
          />
        {/snippet}
      </SortableList>
      </div>

      {#if unplacedCount > 0}
        <section class="dock-unplaced" class:folded={narrow} aria-label="Unplaced terminals"
          data-testid="dock-unplaced">
          <div class="unplaced-title" title="Running, but no desktop shows them">Unplaced</div>
          {#each unplacedHosts as host (host.key)}
            {#each host.processes as p (p.processId)}
              {@const reachable = canReach(p, host)}
              <div class="unplaced-row" data-testid="unplaced-row" data-process-id={p.processId}>
                <StateRing state={unplacedRing(p)} announce={false} />
                <div class="unplaced-text">
                  <span class="unplaced-name" title={[p.command, ...(p.args ?? [])].join(' ')}>{unplacedLabel(p)}</span>
                  {#if host.uri}<span class="unplaced-host" title={hostTitleOf(host.key, host.label)}>{hostLabelOf(host.key, host.label)}</span>{/if}
                </div>
                {#if p.usePty}
                  <button type="button" class="dock-action" disabled={!reachable} onclick={() => showHere(p, host)}
                    title={reachable ? 'Show it as a pane on this desktop' : 'Open a terminal on its host first'}>Show</button>
                {/if}
                <button type="button" class="dock-action" disabled={!reachable} onclick={() => endUnplaced(p, host)}
                  title={reachable ? 'End it' : 'Open a terminal on its host first'}>End</button>
              </div>
            {/each}
          {/each}
        </section>
      {/if}

      {#if fleetLeases.length > 0}
        <section class="dock-unplaced" class:folded={dockStore.collapsed} aria-label="Fleet leases"
          data-testid="dock-fleet">
          <div class="unplaced-title" title="Shared machines agents are holding or waiting for (beaglectl fleet)">Leases</div>
          {#each fleetLeases as l (l.id)}
            <div class="unplaced-row" data-testid="fleet-lease-row" data-lease-id={l.id}>
              <div class="unplaced-text">
                <span class="unplaced-name" title={l.reason ?? ''}>
                  {l.state === 'held' ? l.resource : `waiting #${l.position}: ${l.target}`}{l.reason ? ` - ${l.reason}` : ''}
                </span>
                <span class="unplaced-host">{fleetHolderLabel(l)} · {fleetAge(l, fleetNow)}</span>
              </div>
              <button type="button" class="dock-action" onclick={() => releaseLease(l)}
                title="Release it (asks first)">Release</button>
            </div>
          {/each}
        </section>
      {/if}

      <!-- Background work: mounted always (the lists subscribe in onMount), folded away when
           the rail is collapsed to its card column. -->
      <div class="dock-section" class:folded={narrow}>
        <BackgroundProcessList
          bind:this={processListRef}
          {expandedSection}
          onExpandSection={(s) => { expandedSection = s; }}
          onCountChange={(r, t) => { processRunning = r; processTotal = t; }}
        />
        <BackgroundJobList
          bind:this={jobListRef}
          {expandedSection}
          onExpandSection={(s) => { expandedSection = s; }}
          onCountChange={(r, t) => { jobRunning = r; jobTotal = t; }}
        />
      </div>

      {#if drop && !narrow && dockedProcesses.length === 0}
        <div class="drop-hint" data-testid="dock-drop-hint">Release to dock it here</div>
      {:else if contentCount === 0 && !narrow}
        <div class="empty-state">
          <p>Nothing on the dock</p>
          <p class="hint">Ctrl+Shift+D (or Ctrl+B then d) sends the process in front here. You can also dock one from
            its taskbar menu, press "Background" while a command runs, or use Start-Job in PowerShell.</p>
        </div>
      {/if}
    </div>

    <!-- Pegged to the bottom of the rail, outside the scrolling cards: a live gauge you have to
         scroll to find is not one. -->
    {#if dockProjects.length > 0}
      <div class="dock-footer">
        <section class="dock-unplaced" class:folded={dockStore.collapsed} aria-label="Projects"
          data-testid="dock-projects-summary">
          <ProjectDockLines projects={dockProjects} onOpen={(key) => projectPanel.open(key)} limit={4} />
        </section>
      </div>
    {/if}
    {#if fleetAllocationStore.available}
      <div class="dock-footer">
      <section class="dock-unplaced" class:folded={dockStore.collapsed} aria-label="Fleet"
        data-testid="dock-fleet-summary">
        <FleetDockLines snapshot={fleetAllocationStore.snapshot} onOpen={(host) => fleetPanel.open(host)} />
      </section>
      </div>
    {/if}
  </aside>

<style>
  .dock-sidebar {
    position: relative;
    flex-shrink: 0;
    display: flex;
    flex-direction: column;
    background-color: var(--bg-secondary);
    border-left: 1px solid var(--border-color);
    overflow: hidden;
    transition: width 0.15s ease;
  }

  /* Suppress the width transition while dragging, or the rail lags the cursor. A process carried
     toward the dock does not animate it either (#83): out, highlighted, gone, all at once. */
  .dock-sidebar.resizing,
  .dock-sidebar.drop-ready {
    transition: none;
  }

  /* Out only for a drop: the strip shows no sections, whichever way each one folds itself. */
  .dock-sidebar.drop-only .dock-unplaced,
  .dock-sidebar.drop-only .dock-footer {
    display: none;
  }

  /* A process carried over the dock: a static accent edge and tint say a release docks it. */
  .dock-sidebar.drop-target {
    box-shadow: inset 0 0 0 2px var(--accent, #4a9eff);
    background-color: color-mix(in srgb, var(--accent, #4a9eff) 10%, var(--bg-secondary));
  }

  .drop-hint {
    margin: 8px 4px;
    padding: 14px 8px;
    border: 1px dashed var(--accent, #4a9eff);
    border-radius: 4px;
    text-align: center;
    font-size: 11px;
    opacity: 0.85;
  }

  .dock-resize-handle {
    position: absolute;
    left: 0;
    top: 0;
    bottom: 0;
    width: 4px;
    cursor: ew-resize;
    z-index: 5;
  }

  .dock-resize-handle:hover {
    background-color: var(--accent, #4a9eff);
    opacity: 0.5;
  }

  .dock-header {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm, 6px);
    padding: 6px 8px;
    border-bottom: 1px solid var(--border-color);
  }

  .dock-title {
    font-size: 11px;
    text-transform: uppercase;
    letter-spacing: 0.04em;
    opacity: 0.7;
    flex: 1;
  }

  .dock-count {
    font-size: 10px;
    opacity: 0.6;
  }

  .dock-collapse {
    background: none;
    border: none;
    color: inherit;
    cursor: pointer;
    opacity: 0.7;
    font-size: 12px;
    padding: 0 2px;
  }

  .dock-collapse:hover {
    opacity: 1;
  }

  .dock-hide {
    display: inline-flex;
    align-items: center;
    background: none;
    border: 1px solid transparent;
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    opacity: 0.8;
    padding: 2px 3px;
    line-height: 1;
  }

  .dock-hide:hover,
  .dock-hide:focus-visible {
    opacity: 1;
    border-color: var(--border-color);
  }

  /* The strip is 40px wide: its header's controls stack. */
  .dock-sidebar.collapsed .dock-header {
    flex-direction: column;
    gap: 4px;
    padding: 6px 2px;
  }

  .dock-cards {
    display: flex;
    flex-direction: column;
    gap: 4px;
    padding: 6px;
    overflow-y: auto;
    flex: 1;
    min-height: 0;
  }

  /* Hidden and folded are CSS so the lists inside keep their subscriptions. */
  .dock-sidebar.hidden,
  .dock-section.folded {
    display: none;
  }

  .dock-action {
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    font-size: 10px;
    padding: 1px 6px;
    opacity: 0.8;
  }

  .dock-action:disabled {
    opacity: 0.4;
    cursor: default;
  }

  .dock-unplaced {
    border-top: 1px solid var(--border-color);
    padding: 6px 4px;
  }

  /* Never scrolls and never shrinks: the cards above give way instead. */
  .dock-footer {
    flex-shrink: 0;
    overflow: hidden;
    padding: 0 6px;
  }

  .dock-unplaced.folded .unplaced-title,
  .dock-unplaced.folded .unplaced-text,
  .dock-unplaced.folded .dock-action {
    display: none;
  }

  .unplaced-title {
    font-size: 10px;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--fg-muted);
    padding: 0 4px 4px;
  }

  .dock-unplaced.folded :global(.fleet-lines) {
    display: none;
  }

  /* The row hosts its StateRing (an absolutely placed overlay): without a box of its own the ring
     sized itself to the nearest positioned ancestor, the whole dock, and framed the drawer. */
  .unplaced-row {
    position: relative;
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 3px 4px;
  }

  .unplaced-text {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
  }

  .unplaced-name {
    font-size: 12px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .unplaced-host {
    font-size: 10px;
    color: var(--fg-muted);
  }

  .dock-action:hover {
    opacity: 1;
    background-color: var(--bg-hover, rgba(255, 255, 255, 0.06));
  }

  /* A wrapper for the dock's key context only: it adds no box of its own. */
  .dock-docked {
    display: contents;
  }

  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    padding: 0;
    margin: -1px;
    overflow: hidden;
    clip: rect(0, 0, 0, 0);
    white-space: nowrap;
    border: 0;
  }

  .empty-state {
    padding: 16px 8px;
    text-align: center;
    color: var(--fg-muted);
    font-size: 12px;
  }

  .empty-state p {
    margin: 0;
  }

  .empty-state .hint {
    margin-top: 4px;
    font-size: 11px;
    opacity: 0.7;
  }
</style>
