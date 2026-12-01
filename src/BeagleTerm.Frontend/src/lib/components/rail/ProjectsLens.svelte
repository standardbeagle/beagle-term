<script lang="ts" module>
  import { hostLabelOf } from '$lib/utils/host-name';
  import type { CheckoutGroup, FolderGroup, ProjectGroup, ProjectMember, ProjectsView } from '$lib/utils/rail-projects';

  export type ProjectRow =
    | { kind: 'project'; key: string; level: 1; tree: 'projects'; group: ProjectGroup; open: boolean; parent: null }
    | { kind: 'checkout'; key: string; level: 2; tree: 'projects'; group: ProjectGroup; checkout: CheckoutGroup; open: boolean; parent: string }
    | { kind: 'folder'; key: string; level: 1; tree: 'unknown' | 'none'; folder: FolderGroup; open: boolean; parent: null }
    | { kind: 'leaf'; key: string; level: 2 | 3; tree: 'projects' | 'unknown' | 'none'; member: ProjectMember; parent: string };

  /**
   * The visible rows, in order (§5.3 roles): a project (L1) > a checkout (L2, only when it has more
   * than one) > its leaves. Folded rows hide their children. Pure, so ordering is tested directly.
   */
  export function projectRows(view: ProjectsView, isFolded: (key: string) => boolean): ProjectRow[] {
    const rows: ProjectRow[] = [];
    for (const group of view.projects) {
      const open = group.checkouts.length > 0 && !isFolded(group.key);
      rows.push({ kind: 'project', key: `project:${group.key}`, level: 1, tree: 'projects', group, open, parent: null });
      if (!open) continue;
      const parentKey = `project:${group.key}`;
      if (group.checkouts.length === 1) {
        for (const member of group.checkouts[0].members)
          rows.push({ kind: 'leaf', key: `${parentKey}/${member.node.key}`, level: 2, tree: 'projects', member, parent: parentKey });
        continue;
      }
      for (const checkout of group.checkouts) {
        const cKey = `checkout:${checkout.key}`;
        const cOpen = !isFolded(cKey);
        rows.push({ kind: 'checkout', key: cKey, level: 2, tree: 'projects', group, checkout, open: cOpen, parent: parentKey });
        if (!cOpen) continue;
        for (const member of checkout.members)
          rows.push({ kind: 'leaf', key: `${cKey}/${member.node.key}`, level: 3, tree: 'projects', member, parent: cKey });
      }
    }
    for (const [tree, folders] of [['unknown', view.unknown], ['none', view.noRepo]] as const) {
      for (const folder of folders) {
        const fKey = `folder:${tree}:${folder.key}`;
        const open = !isFolded(fKey);
        rows.push({ kind: 'folder', key: fKey, level: 1, tree, folder, open, parent: null });
        if (!open) continue;
        for (const member of folder.members)
          rows.push({ kind: 'leaf', key: `${fKey}/${member.node.key}`, level: 2, tree, member, parent: fKey });
      }
    }
    return rows;
  }
</script>

<script lang="ts">
  /**
   * The Projects lens (spec v11 §6, phase 3): the same work as Sessions, by repository. Three trees
   * — Projects, Unknown repository, No repository — under one roving tab stop.
   *
   * Row contract (§6): a project, checkout or folder row EXPANDS on click/Enter (a repository is not
   * a place); its chevron leads the row, and it has no "open" affordance. A leaf goes to its work
   * exactly as in Sessions. An empty pinned project's Enter starts "New session here".
   */
  import { tick } from 'svelte';
  import { projectsStore } from '$lib/stores/projects.svelte';
  import { railClock, railStore } from '$lib/stores/rail.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { openNode } from '$lib/utils/rail-open';
  import { hostUriOf } from '$lib/utils/connection-summary';
  import { isEmptyPinned } from '$lib/utils/rail-projects';
  import { cdCommand, startSessionRunning } from '$lib/utils/start-session';
  import type { ContextMenuItem } from '../ContextMenu.svelte';
  import NodeRow from './NodeRow.svelte';
  import HostTag from './HostTag.svelte';
  import RailIcon from './rail-icons.svelte';
  import ReviewsSection from './ReviewsSection.svelte';

  interface Props {
    onFocusWork?: () => void;
    onLeave?: () => void;
    onMenu?: (x: number, y: number, items: ContextMenuItem[]) => void;
  }

  let { onFocusWork, onLeave, onMenu }: Props = $props();

  const projects = projectsStore();
  const view = $derived(projects.view);
  const rows = $derived(projectRows(view, (k) => projects.isFolded(k)));
  const empty = $derived(rows.length === 0);

  $effect(() => {
    const lifetime = new AbortController();
    void projects.load(lifetime.signal);
    return () => lifetime.abort();
  });
  $effect(() => {
    if (!rows.some((r) => r.kind === 'leaf')) return;
    return railClock.acquire();
  });

  let overlayManager: ReturnType<typeof getOverlayManager> | undefined;
  try {
    overlayManager = getOverlayManager();
  } catch {
    overlayManager = undefined;
  }

  let stopKey = $state<string | null>(null);
  const stop = $derived(rows.some((r) => r.key === stopKey) ? stopKey : (rows[0]?.key ?? null));
  let rootEl: HTMLDivElement | undefined = $state();
  /** Per empty pinned project: what its New session is doing. */
  let starting = $state<Record<string, 'connecting' | { failed: string }>>({});

  const activeShell = $derived.by(() => {
    const d = desktopStore.activeDesktop;
    const proc = d?.processes.find((p) => p.id === d.foregroundProcessId);
    return proc?.sessionManagerId ? sessionManagerStore.getSessionManager(proc.sessionManagerId) : undefined;
  });

  /** The focusable row: a parent row itself, or the treeitem inside a leaf's wrapper. */
  function rowEl(key: string): HTMLElement | null {
    const el = rootEl?.querySelector<HTMLElement>(`[data-prow="${CSS.escape(key)}"]`) ?? null;
    return el?.getAttribute('role') === 'treeitem' ? el : (el?.querySelector<HTMLElement>('[role="treeitem"]') ?? null);
  }

  async function focusKey(key: string) {
    stopKey = key;
    await tick();
    rowEl(key)?.focus();
  }

  export function focusFirst(): boolean {
    if (!stop) return false;
    void focusKey(stop);
    return true;
  }

  export function hasFocus(): boolean {
    return !!rootEl?.contains(document.activeElement);
  }

  /** A pin's host by the one host-name rule; a pin with no host is this PC. */
  function pinHost(key: string | null | undefined, label?: string | null): string {
    return hostLabelOf(key ?? 'local', label);
  }

  async function newSessionHere(group: ProjectGroup) {
    const pin = group.pin;
    if (!pin) return;
    const uri = pin.hostKey ? (pin.uri ?? hostUriOf(pin.hostKey) ?? null) : null;
    if (pin.hostKey && !uri) {
      starting = { ...starting, [group.key]: { failed: `no way to reach ${pinHost(pin.hostKey, pin.hostLabel)}` } };
      return;
    }
    starting = { ...starting, [group.key]: 'connecting' };
    const outcome = await startSessionRunning(uri, cdCommand(pin.path), { bashMode: false });
    if (outcome.ok) {
      const { [group.key]: _done, ...rest } = starting;
      starting = rest;
      onFocusWork?.();
    } else {
      const host = pinHost(pin.hostKey, pin.hostLabel);
      starting = { ...starting, [group.key]: { failed: `couldn't reach ${host}` } };
      railStore.say(`Couldn't reach ${host}: ${outcome.reason}.`);
    }
  }

  function activate(row: ProjectRow, stay = false) {
    stopKey = row.key;
    if (row.kind === 'leaf') {
      openNode(row.member.node.activate, overlayManager);
      if (!stay) onFocusWork?.();
      return;
    }
    if (row.kind === 'project' && isEmptyPinned(row.group)) {
      if (starting[row.group.key] !== 'connecting') void newSessionHere(row.group);
      return;
    }
    toggle(row);
  }

  function toggle(row: ProjectRow, value?: boolean) {
    if (row.kind === 'leaf') return;
    const key = row.kind === 'project' ? row.group.key : row.key;
    const fold = value === undefined ? row.open : !value;
    projects.setFolded(key, fold);
  }

  function menuFor(row: ProjectRow): ContextMenuItem[] {
    const items: ContextMenuItem[] = [];
    const copy = (text: string) => void navigator.clipboard?.writeText(text);
    if (row.kind === 'project') {
      const g = row.group;
      if (isEmptyPinned(g)) items.push({ label: 'New session here', action: () => void newSessionHere(g) });
      if (g.pinned) items.push({ label: 'Unpin', action: () => projects.unpin(g.key) });
      else {
        const first = g.checkouts[0]?.members[0];
        if (first?.repo) {
          const repo = first.repo;
          items.push({ label: 'Pin project', action: () => projects.pinRepo(repo, first.hostKey, first.hostLabel, first.hostKey ? hostUriOf(first.hostKey) : undefined) });
        }
      }
      if (g.originUrl) items.push({ label: 'Copy remote URL', action: () => copy(g.originUrl!) });
    } else if (row.kind === 'checkout') {
      items.push({ label: 'Copy path', action: () => copy(row.checkout.root) });
    } else if (row.kind === 'folder' && row.folder.path) {
      const path = row.folder.path;
      items.push({ label: 'Copy path', action: () => copy(path) });
    }
    return items;
  }

  function openMenu(row: ProjectRow, x: number, y: number) {
    const items = menuFor(row);
    if (items.length > 0) onMenu?.(x, y, items);
  }

  function handleKeydown(e: KeyboardEvent, row: ProjectRow) {
    const at = rows.findIndex((r) => r.key === row.key);
    let next: ProjectRow | undefined;
    switch (e.key) {
      case 'ArrowDown': next = rows[Math.min(at + 1, rows.length - 1)]; break;
      case 'ArrowUp': next = rows[Math.max(at - 1, 0)]; break;
      case 'Home': next = rows[0]; break;
      case 'End': next = rows[rows.length - 1]; break;
      case 'ArrowRight':
        if (row.kind !== 'leaf') {
          if (!row.open && !(row.kind === 'project' && isEmptyPinned(row.group))) toggle(row, true);
          else next = rows[at + 1]?.parent === row.key ? rows[at + 1] : undefined;
        }
        break;
      case 'ArrowLeft':
        if (row.kind !== 'leaf' && row.open) toggle(row, false);
        else if (row.parent) next = rows.find((r) => r.key === row.parent);
        break;
      case 'Enter':
        e.preventDefault();
        activate(row, e.ctrlKey || e.metaKey);
        return;
      case 'ContextMenu':
      case 'F10':
        if (e.key === 'F10' && !e.shiftKey) return;
        e.preventDefault();
        {
          const r = (e.currentTarget as HTMLElement).getBoundingClientRect();
          openMenu(row, r.left + 24, r.bottom);
        }
        return;
      case 'Escape':
        e.preventDefault();
        onLeave?.();
        return;
      case 'w':
      case 'W':
        if (e.ctrlKey && !e.shiftKey && !e.altKey) {
          e.preventDefault();
          e.stopPropagation();
          railStore.noteConsumedKey('Ctrl+W', 'Ctrl+W closes a desktop. Focus a desktop row in Sessions to do that.');
        }
        return;
      default:
        return;
    }
    e.preventDefault();
    if (next) void focusKey(next.key);
  }

  function siblings(row: ProjectRow): { pos: number; size: number } {
    const peers = rows.filter((r) => r.parent === row.parent && r.tree === row.tree);
    return { pos: peers.findIndex((r) => r.key === row.key) + 1, size: peers.length };
  }

  function projectName(g: ProjectGroup): string {
    const state = starting[g.key];
    const where = g.pin ? [`on ${pinHost(g.pin.hostKey, g.pin.hostLabel)}`, g.pin.path] : [];
    if (isEmptyPinned(g)) {
      const tail = state === 'connecting' ? 'connecting.' : state ? `${state.failed}. Enter retries.` : 'no sessions. Enter starts a session here.';
      return [g.name, 'pinned project', ...where, tail].join(', ');
    }
    const count = g.checkouts.reduce((n, c) => n + c.members.length, 0);
    return [g.name, g.owner, g.pinned ? 'pinned project' : 'project', g.checkouts.map((c) => c.branch).filter(Boolean)[0], `${count} ${count === 1 ? 'item' : 'items'}`]
      .filter(Boolean).join(', ');
  }
</script>

<div class="projects" bind:this={rootEl} data-testid="projects-lens">
  {#if empty}
    <div class="empty" data-testid="projects-empty">
      <span>Projects appear when a session is inside a git repository.</span>
      {#if activeShell?.repo?.state === 'repo'}
        {@const shell = activeShell}
        <button
          type="button"
          class="pin-btn"
          onclick={() => projects.pinRepo(shell.repo!, shell.connectionKey ?? null, shell.hostLabel ?? null, shell.connectionUri ?? undefined)}
        ><RailIcon name="pin" /> Pin the current folder</button>
      {/if}
    </div>
  {/if}

  {#each [['projects', 'Projects', null], ['unknown', 'Unknown repository', 'Unknown repository'], ['none', 'No repository', 'No repository']] as const as [tree, label, heading] (tree)}
    {@const treeRows = rows.filter((r) => r.tree === tree)}
    {#if treeRows.length > 0}
      {#if heading}
        <div class="sec" aria-hidden="true"><span>{heading}</span><span class="line"></span></div>
      {/if}
      <div role="tree" aria-label={label} data-testid="projects-tree-{tree}">
        {#each treeRows as row (row.key)}
          {@const sib = siblings(row)}
          {#if row.kind === 'leaf'}
            <!-- svelte-ignore a11y_no_static_element_interactions (the treeitem inside owns the role) -->
            <div
              class="leaf-wrap"
              style:--indent="{row.level === 3 ? 30 : 16}px"
              data-prow={row.key}
              onkeydown={(e) => handleKeydown(e, row)}
              onfocusin={() => { stopKey = row.key; }}
              oncontextmenu={(e) => { e.preventDefault(); openMenu(row, e.clientX, e.clientY); }}
            >
              <NodeRow
                node={row.member.node}
                now={railClock.now}
                tabStop={row.key === stop}
                level={row.level}
                posinset={sib.pos}
                setsize={sib.size}
                crumb={row.member.desktopName}
                onActivate={() => activate(row)}
              />
            </div>
          {:else}
            {@const emptyPin = row.kind === 'project' && isEmptyPinned(row.group)}
            {@const st = row.kind === 'project' ? starting[row.group.key] : undefined}
            <!-- svelte-ignore a11y_click_events_have_key_events (keys on keydown) -->
            <div
              class="parent"
              class:l2={row.level === 2}
              role="treeitem"
              aria-level={row.level}
              aria-posinset={sib.pos}
              aria-setsize={sib.size}
              aria-selected={false}
              aria-expanded={emptyPin ? undefined : row.open}
              aria-label={row.kind === 'project' ? projectName(row.group) : undefined}
              tabindex={row.key === stop ? 0 : -1}
              data-prow={row.key}
              data-kind={row.kind}
              onkeydown={(e) => handleKeydown(e, row)}
              onfocus={() => { stopKey = row.key; }}
              onclick={() => activate(row)}
              oncontextmenu={(e) => { e.preventDefault(); openMenu(row, e.clientX, e.clientY); }}
            >
              <span class="chev" class:open={row.open} class:none={emptyPin} aria-hidden="true"><RailIcon name="chev" /></span>
              <span class="tile" aria-hidden="true">
                <RailIcon name={row.kind === 'checkout' ? 'branch' : 'folder'} />
              </span>
              <span class="tx">
                {#if row.kind === 'project'}
                  <span class="l1">
                    <span class="t">{row.group.name}</span>
                    {#if row.group.pinned}<span class="pinned" title="Pinned"><RailIcon name="pin" size={10} /></span>{/if}
                  </span>
                  <span class="m">
                    {#if emptyPin}
                      {#if st === 'connecting'}
                        connecting {pinHost(row.group.pin?.hostKey, row.group.pin?.hostLabel)}…
                      {:else if st}
                        <span class="err">{st.failed}</span>
                      {:else}
                        pinned · no sessions
                      {/if}
                    {:else}
                      {[row.group.owner, row.group.checkouts.length === 1 ? row.group.checkouts[0].branch : `${row.group.checkouts.length} checkouts`].filter(Boolean).join(' · ')}
                    {/if}
                  </span>
                {:else if row.kind === 'checkout'}
                  <span class="l1">
                    {#if row.checkout.hostLabel}<HostTag label={row.checkout.hostLabel} title={`on ${row.checkout.hostLabel}`} />{/if}
                    <span class="t">{row.checkout.branch ?? (row.checkout.detached ? 'detached' : 'checkout')}</span>
                  </span>
                  {#if row.checkout.showPath || row.checkout.isLinkedWorktree}
                    <span class="m" title={row.checkout.root}>{row.checkout.isLinkedWorktree ? 'worktree · ' : ''}{row.checkout.root}</span>
                  {/if}
                {:else}
                  <span class="l1">
                    {#if row.folder.hostKey}<HostTag label={pinHost(row.folder.hostKey, row.folder.hostLabel)} title={`on ${pinHost(row.folder.hostKey, row.folder.hostLabel)}`} />{/if}
                    <span class="t" title={row.folder.path ?? ''}>{row.folder.path ?? 'unknown folder'}</span>
                  </span>
                {/if}
              </span>
              {#if emptyPin && st !== 'connecting'}
                <span class="new" aria-hidden="true">{st ? 'Retry' : 'New session'}{#if row.key === stop}<kbd title="Enter">↵</kbd>{/if}</span>
              {/if}
            </div>
          {/if}
        {/each}
      </div>
    {/if}
  {/each}

  <!-- Review panels waiting on the user, and each project's archive of the ones closed. -->
  <ReviewsSection />
</div>

<style>
  .projects {
    display: flex;
    flex-direction: column;
    padding-bottom: 8px;
  }

  .sec {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 10px 10px 4px;
    font-size: var(--fs-meta);
    font-weight: 600;
    color: var(--text-muted);
  }

  .sec .line {
    flex: 1;
    height: 1px;
    background: var(--border);
  }

  .parent {
    display: flex;
    align-items: flex-start;
    gap: 8px;
    min-height: 26px;
    margin: 0 6px 0 0;
    padding: 4px 6px 4px 0;
    border-radius: 4px;
    font-size: var(--fs-meta);
    line-height: 1.35;
    color: var(--text-primary);
    cursor: default;
    outline: none;
  }

  .parent.l2 {
    padding-left: 14px;
  }

  .parent:hover {
    background: var(--rail-hover);
  }

  .parent:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .chev {
    flex: none;
    width: 12px;
    height: 18px;
    display: grid;
    place-items: center;
    color: var(--text-muted);
    transition: transform 0.1s;
  }

  .chev.open {
    transform: rotate(90deg);
  }

  .chev.none {
    visibility: hidden;
  }

  .tile {
    flex: none;
    width: 14px;
    height: 18px;
    display: grid;
    place-items: center;
    color: var(--text-muted);
  }

  .tx {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
  }

  .l1 {
    display: flex;
    align-items: baseline;
    gap: 6px;
    min-width: 0;
  }

  .t {
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
    font-weight: 600;
  }

  .parent.l2 .t {
    font-weight: 400;
  }

  .pinned {
    display: grid;
    color: var(--text-muted);
  }

  .m {
    color: var(--text-muted);
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .err {
    color: var(--tx-error);
  }

  .new {
    flex: none;
    align-self: center;
    display: flex;
    align-items: center;
    gap: 4px;
    padding: 1px 6px;
    border: 1px solid var(--border);
    border-radius: 4px;
    color: var(--text-primary);
    font-size: var(--fs-meta);
  }

  .new kbd {
    font-family: var(--font-ui);
    color: var(--text-muted);
  }

  .leaf-wrap {
    padding-left: var(--indent);
    outline: none;
  }

  .empty {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 8px;
    padding: 24px 16px;
    text-align: center;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }

  .pin-btn {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 3px 10px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-overlay);
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
  }

  .pin-btn:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
</style>
