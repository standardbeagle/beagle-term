<script lang="ts" module>
  import type { SessionManagerState } from '$lib/types/session-models';
  import type { EarlyBuild } from '$lib/utils/early-build';
  import type { LiveUpgradeStatus } from '$lib/utils/live-upgrade';

  /** Where a desktop runs, as its host tag shows it. Absent for a local desktop. */
  export interface DesktopRowHost {
    /** Never empty: the host name, else the connection kind. */
    label: string;
    title: string;
    state?: SessionManagerState;
    color?: string;
    /** The host's server being (or just) upgraded live: a status on the tag, never a message. */
    upgrade?: LiveUpgradeStatus | null;
    /** The host keeps an early build of the session server for now. */
    early?: EarlyBuild | null;
    /** The name adds nothing to the row (the desktop is named after it, or it is this computer): the tag is its dot. */
    quiet?: boolean;
  }
</script>

<script lang="ts">
  /**
   * One desktop in the rail (spec v11 §4.1, §7.4): a monogram tile with its corner badge, the
   * project its terminals work in and then its own name, and a meta line that describes the DESKTOP: what its terminals are doing, then its home machine once
   * (`1 needs you · 3 working · buildhost2`, Decision 3/7). Only a desktop of one terminal shows that terminal's
   * branch, path and status badges: with several, they would be one terminal's facts worn by all of
   * them (each is on its own row). Replaces `DesktopCard.svelte` and keeps
   * every contract the E2E suite reads from it (§9.1): the root is `card tab` with `active` /
   * `needs-input` / `collapsed`; `.tab-name` (absent when collapsed); `.tab-rename-input`;
   * `.tab-close`; `.card-initials`; `.state-indicator`; `.connection-badge`; `.unread-badge`.
   *
   * A level-1 item of the "Open desktops" tree (§5.3). Its children are a `role=group` the tree
   * renders right after it, owned through `aria-owns` so this element can stay the `.card.tab`
   * every spec clicks. The chevron toggles them; a click on the row activates and never toggles
   * (§4.1). No key handling here: the tree owns the keys and the roving tab stop.
   */
  import { tick } from 'svelte';
  import type { Desktop } from '$lib/types/desktop';
  import {
    DESKTOP_BADGE_LABEL,
    desktopBadge,
    desktopStateIndicator
  } from '$lib/utils/desktop-aggregate';
  import { monogram } from '$lib/utils/monogram';
  import { aggregatePhrases, EMPTY_AGGREGATE, type NodeAggregate } from '$lib/utils/rail-nodes';
  import { nameLeadsWithProject, splitAfterProject, type ProjectLead } from '$lib/utils/desktop-project-lead';
  import Monogram from './Monogram.svelte';
  import HostTag from './HostTag.svelte';
  import UpgradeNow from './UpgradeNow.svelte';
  import { earlyBuildTooltip } from '$lib/utils/early-build';
  import { upgradeLabel, upgradeTooltip } from '$lib/utils/live-upgrade';
  import MetaLine, { type MetaPhrase } from './MetaLine.svelte';
  import RailIcon from './rail-icons.svelte';
  import RailName from './RailName.svelte';
  import type { RailRoom } from '$lib/utils/rail-fit';
  import ActivityBadges from '../ActivityBadges.svelte';
  import { badgeText, type OwnedBadge } from '$lib/terminal/activity-badges';
  import CountMark from '../marks/CountMark.svelte';
  import { processMessages } from '$lib/stores/process-messages.svelte';
  import { openMessages } from '$lib/stores/terminal-marks';
  import { unreadWords } from '$lib/utils/unread-messages';

  interface Props {
    desktop: Desktop;
    isActive: boolean;
    canClose: boolean;
    collapsed: boolean;
    /** What the list's width has room for: in a narrow one the name comes before the line below it (rail-fit.ts). */
    room?: RailRoom;
    /** Lines for the desktop's own name under its project's, in a narrow list. */
    ownLines?: 1 | 2;
    /** `desktopStore.isDesktopExecuting` — the one definition of a desktop executing (§2.4). */
    executing: boolean;
    hasError?: boolean;
    /** Something on the desktop is blocked on the user. Distinct from executing and from failed. */
    needsInput?: boolean;
    /** Something finished or sent a notice while the user was away. */
    hasNews?: boolean;
    unreadCount?: number;
    /** The worst connection state across the desktop's remote session managers, if any. */
    connectionIndicator?: SessionManagerState;
    host?: DesktopRowHost;
    /**
     * The desktop's home machine when it is this computer (Decision 3): named in plain text at the end of the meta line,
     * never as a connection badge. Absent when the name already says it, and while a remote host's tag (`host`) is shown.
     */
    home?: { label: string; title: string };
    /** A local desktop (no host tag) while this computer's own server is being, or was just, upgraded live. */
    localUpgrade?: LiveUpgradeStatus | null;
    profileColor?: string;
    gitBranch?: string;
    cwd?: string;
    renameRequested?: boolean;
    /** This row holds the tree's one tab stop. */
    tabStop?: boolean;
    /** The desktop's children, counted (rail graph). */
    aggregate?: NodeAggregate;
    /**
     * The project its terminals work in (desktop-project-lead.ts): the row's first and strongest text, before the
     * desktop's own name — "the summary text should never bury the project name". A folder standing in for one is the
     * meta line's first phrase instead. Absent when nothing names either.
     */
    project?: ProjectLead;
    /**
     * Status badges its one terminal's program set (`key=value`, activity-badges.ts), while that
     * terminal has no row of its own below to carry them: shown under the name, pressable on mousedown like the row's other buttons. Never attention — no class, no badge.
     */
    badges?: OwnedBadge[];
    /** Its terminals with no row of their own below: their unread messages are marked here. */
    mailIds?: readonly string[];
    expanded?: boolean;
    /** The id of the children group this row owns while expanded. */
    groupId?: string;
    posinset?: number;
    setsize?: number;
    onToggle?: () => void;
    onActivate: () => void;
    onClose: () => void;
    onRename: (newName: string) => void;
    onRenameHandled?: () => void;
    onContextMenu?: (e: MouseEvent) => void;
    /** A press on the row: the tree decides whether it becomes a drag (utils/pointer-drag.ts). */
    onPressDrag?: (e: PointerEvent) => void;
    /** This desktop is being dragged (lifted). */
    dragging?: boolean;
    /** A process being dragged would move to this desktop if released here. */
    dropTarget?: boolean;
  }

  let {
    desktop,
    isActive,
    canClose,
    collapsed,
    room = 'all',
    ownLines = 1,
    executing,
    hasError = false,
    needsInput = false,
    hasNews = false,
    unreadCount = 0,
    connectionIndicator,
    host,
    home,
    localUpgrade = null,
    profileColor,
    gitBranch,
    cwd,
    renameRequested = false,
    tabStop = false,
    aggregate = EMPTY_AGGREGATE,
    project,
    badges = [],
    mailIds = [],
    expanded = false,
    groupId,
    posinset,
    setsize,
    onToggle,
    onActivate,
    onClose,
    onRename,
    onRenameHandled,
    onContextMenu,
    onPressDrag,
    dragging = false,
    dropTarget = false
  }: Props = $props();

  let renaming = $state(false);
  let renameValue = $state('');
  let renameInput = $state<HTMLInputElement | undefined>();
  let rowEl: HTMLDivElement | undefined = $state();

  /** The rename field is gone: a keyboard user who was in it is back on the row, not on <body>. */
  function endRename() {
    renaming = false;
    void tick().then(() => {
      const at = document.activeElement;
      if (!at || at === document.body) rowEl?.focus();
    });
  }

  const processCount = $derived(desktop.processes.length);
  const initials = $derived(monogram(desktop.name));
  const indicator = $derived(desktopStateIndicator(processCount, executing, hasError));
  // The open desktop has nothing unseen: looking at it is what clears news (attentionStore).
  const unseen = $derived(!isActive && (hasNews || unreadCount > 0));
  // A child blocked on the user raises the badge even before attention escalates it; the
  // `needs-input` CLASS stays attention's alone (it is what the needs-input spec reads).
  const badge = $derived(
    desktopBadge({ needsInput: needsInput || aggregate.needs > 0, connection: connectionIndicator, executing, failed: hasError, unseen })
  );
  const mail = $derived(processMessages.unread(mailIds));
  const hasChildren = $derived(aggregate.total > 0);
  const waitsForUser = (count: string) => / needs? you$/.test(count);
  /** Worst first; where the line has room for one of them, the one that waits for the user is first, as on the badge. */
  const counts = $derived.by(() => {
    const all = aggregatePhrases(aggregate);
    return ownLines === 2 ? [...all.filter(waitsForUser), ...all.filter((c) => !waitsForUser(c))] : all;
  });
  const unreadText = $derived(unseen && unreadCount > 0 ? `${unreadCount > 99 ? '99+' : unreadCount} unread` : '');
  const badgeLabel = $derived(
    badge === null ? undefined : badge === 'unseen' && unreadText ? unreadText : DESKTOP_BADGE_LABEL[badge]
  );

  /** Several terminals: the line is about all of them, never one of them's branch and path. */
  const several = $derived(processCount > 1);
  /** The project, when it leads the row; and when the name says it already, only how many more there are. */
  const inProject = $derived(project?.kind === 'project' ? project : undefined);
  const nameSaysIt = $derived(!!inProject && nameLeadsWithProject(desktop.name, inProject.name));
  /** Two names: the project's, then the desktop's own. */
  const beside = $derived(!!inProject && !nameSaysIt);
  const narrow = $derived(!collapsed && room !== 'all');
  /**
   * A narrow row's names: the project's, and the desktop's own on the line under it. A name that says the project itself
   * is cut after it, so that neither the project nor what the name adds is lost in the middle of one long name.
   */
  const names = $derived.by<[string, string] | null>(() =>
    !narrow || !inProject ? null : nameSaysIt ? splitAfterProject(desktop.name, inProject.name) : [inProject.name, desktop.name]);
  const twoNames = $derived(!!names?.[1]);
  const folder = $derived(project?.kind === 'folder' ? project : undefined);
  /** The first line as shown, in order. */
  const titleWords = $derived(
    !inProject ? [desktop.name]
      : names && twoNames ? [inProject.more > 0 ? `${names[0]} +${inProject.more}` : names[0], names[1]]
      : nameSaysIt ? [desktop.name, inProject.more > 0 ? `+${inProject.more}` : null]
      : [inProject.text, desktop.name]
  );
  /** The phrases before the host: a folder standing in for the project, then the counts. */
  const leadCount = $derived((folder ? 1 : 0) + counts.length);
  /** Open, the row that waits is right below and says so itself: said twice, neither is the one to look at. */
  const saidBelow = $derived(expanded && aggregate.needs > 0);
  /**
   * On a row that waits for the user, the own name's second line says `needs you` instead. The row's height counts both lines
   * whatever is on them (`own-two`), so nothing moves when it starts or stops waiting.
   */
  const needsLine = $derived(ownLines === 2 && aggregate.needs > 0 && !saidBelow);
  const ownWraps = $derived(ownLines === 2 && !needsLine);
  const phrases = $derived.by<MetaPhrase[]>(() => {
    const out: MetaPhrase[] = [];
    // No project anywhere: the folder says where, before the counts and the host.
    if (folder) out.push({ key: 'folder', text: folder.text, title: folder.title, elide: true });
    // Then state, always (Decision 7): `1 needs you · 3 working`, else `idle` — a quiet desktop and an unknown one no
    // longer read the same. One terminal's desktop adds its branch and path after the host.
    for (const text of counts) {
      const waits = waitsForUser(text);
      const tone = waits ? (saidBelow ? undefined : 'needs') : / (failed|lost)$/.test(text) ? 'err' : undefined;
      // The key without the number: "3 running" becomes "2 running" in its place. Swapped for another phrase, the new one
      // can be lost (DesktopRow.counts.mounted.svelte.test.ts).
      const key = waits ? 'needs' : text.replace(/^\d+ /, '');
      // Where a line holds fewer than eleven letters (`ownNameLines`), the words come before the count, which the hover has.
      out.push(ownLines === 2 ? { key, text: waits ? 'needs you' : text, title: text, tone, elide: true } : { key, text, tone });
    }
    if (several) return out;
    if (gitBranch) out.push({ key: 'branch', text: gitBranch, title: gitBranch, elide: true });
    // The path only when the project does not already say where (a folder lead is that path's own label).
    if (cwd && !project) out.push({ key: 'path', text: cwd, title: cwd, elide: true });
    return out;
  });

  const upgrade = $derived(host ? host.upgrade : localUpgrade);
  const wholeLine = $derived([
    ...phrases.slice(0, leadCount).map((p) => p.title ?? p.text),
    host?.title ?? home?.title,
    upgrade ? upgradeTooltip(upgrade) : host?.early ? earlyBuildTooltip(host.early) : null,
    ...phrases.slice(leadCount).map((p) => p.title ?? p.text),
    ...badges.map(badgeText)
  ].filter(Boolean).join(' · '));
  /** Every project, the desktop's own name, and the line below them. */
  const hover = $derived([
    [inProject && (beside || inProject.more > 0) ? inProject.title : null, desktop.name].filter(Boolean).join(' · '), wholeLine
  ].filter(Boolean).join(' — '));

  /**
   * What the row would show a sighted user, then what Enter does (§5.3). The children's counts
   * say "needs you" / "working" themselves, so the badge's own word is not repeated beside them.
   * Expanded/collapsed is `aria-expanded`'s to announce, not the name's.
   */
  const accessibleName = $derived(
    [
      ...titleWords,
      // The host tag and the meta line's phrases, worded and ordered exactly as shown: axe's
      // label-in-name check (WCAG 2.5.3) wants the visible words as one unbroken run of the name, so
      // "on devbox" for a tag reading "devbox" fails it. A branch or path is also how two same-named
      // desktops differ.
      folder?.text,
      ...counts,
      host ? host.label : home ? home.label : null,
      ...phrases.slice(leadCount).map((p) => p.text),
      badgeLabel && !((badge === 'needs' && aggregate.needs > 0) || (badge === 'working' && aggregate.working > 0)) ? badgeLabel : null,
      ...badges.map(badgeText),
      mail ? unreadWords(mail) : null,
      'Enter to open',
      canClose ? 'Delete to close' : null
    ].filter(Boolean).join(', ')
  );

  async function startRename() {
    renaming = true;
    renameValue = desktop.name;
    await tick();
    renameInput?.focus();
    renameInput?.select();
  }

  function commitRename() {
    if (!renaming) return;
    const trimmed = renameValue.trim();
    if (trimmed) onRename(trimmed);
    endRename();
  }

  function handleRenameKeydown(e: KeyboardEvent) {
    if (e.key === 'Enter') {
      e.preventDefault();
      commitRename();
    } else if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      endRename();
    }
  }

  $effect(() => {
    if (renameRequested) {
      void startRename();
      onRenameHandled?.();
    }
  });

  function openMenuFrom(e: MouseEvent) {
    e.stopPropagation();
    e.preventDefault();
    onContextMenu?.(e);
  }
</script>

<!-- svelte-ignore a11y_no_static_element_interactions, a11y_click_events_have_key_events (the tree owns the keys) -->
<div
  bind:this={rowEl}
  class="card tab"
  class:active={isActive}
  class:needs-input={needsInput}
  class:has-news={hasNews && !needsInput}
  class:collapsed
  class:narrow
  class:two-names={twoNames}
  class:own-two={twoNames && ownLines === 2}
  class:short-line={ownLines === 2}
  class:tall={narrow && room === 'tall'}
  class:dragging
  class:drop-target={dropTarget}
  role="treeitem"
  aria-level={1}
  aria-posinset={posinset}
  aria-setsize={setsize}
  aria-expanded={hasChildren && !collapsed ? expanded : undefined}
  aria-owns={hasChildren && !collapsed && expanded ? groupId : undefined}
  aria-selected={isActive}
  tabindex={tabStop ? 0 : -1}
  data-row-key={`desktop:${desktop.id}`}
  aria-live={needsInput || hasNews ? 'polite' : undefined}
  aria-label={accessibleName}
  data-drop-target={dropTarget || undefined}
  style:border-left-color={isActive && profileColor ? profileColor : undefined}
  title={collapsed ? titleWords.filter(Boolean).join(' · ') : 'Double-click to rename'}
  onclick={onActivate}
  ondblclick={() => void startRename()}
  oncontextmenu={(e) => onContextMenu?.(e)}
  onpointerdown={(e) => { if (!renaming) onPressDrag?.(e); }}
>
  {#if !collapsed}
    <!--
      The chevron: the one mouse path to expanding (a click on the row activates, §4.1). A span on
      mousedown like the other row buttons — no focusable descendant in a tree item (§5.3); the
      keyboard has Right/Left and Space. Present but empty when there is nothing to expand, so
      every name starts at the same x.
    -->
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <span
      class="chev"
      class:open={expanded}
      class:none={!hasChildren}
      aria-hidden="true"
      title={hasChildren ? (expanded ? 'Hide what runs here' : 'Show what runs here') : undefined}
      onmousedown={(e) => { e.stopPropagation(); e.preventDefault(); if (hasChildren) onToggle?.(); }}
      onclick={(e) => e.stopPropagation()}
      ondblclick={(e) => e.stopPropagation()}
    >{#if hasChildren}<RailIcon name="chev" />{/if}</span>
  {/if}

  <Monogram
    text={initials}
    tint={profileColor}
    active={isActive}
    badge={saidBelow && badge === 'needs' ? null : badge}
    {indicator}
    {badgeLabel}
  />
  {#if collapsed}
    <span class="corner">{@render mailMark()}</span>
  {/if}

  {#if !collapsed}
    <span class="tx">
      <span class="pair">
      <span class="l1">
        {#if renaming}
          <input
            bind:this={renameInput}
            class="card-rename-input tab-rename-input"
            type="text"
            bind:value={renameValue}
            onblur={commitRename}
            onkeydown={handleRenameKeydown}
            onclick={(e) => e.stopPropagation()}
            ondblclick={(e) => e.stopPropagation()}
            spellcheck="false"
            aria-label="Desktop name"
          />
        {:else}
          <!-- The name goes to a line of its own where both do not fit: neither cuts the other.
               `?.` inside a block that already asked is on purpose: when a store calls `flushSync` during an update (a
               docked program that closes), Svelte can redraw what is in a block before the block's own check, and a read
               that throws takes the whole rail down. -->
          <span class="lead" title={narrow ? hover : undefined}>
            {#if names && twoNames}
              <span class="p" data-testid="desktop-project"><RailName name={names?.[0] ?? ''} more={inProject?.more} wrap /></span>
              <span class="t tab-name beside"><RailName name={names?.[1] ?? ''} wrap={ownWraps} /></span>
            {:else if narrow}
              <span class="t tab-name"><RailName name={desktop.name} more={inProject?.more} wrap /></span>
            {:else}
              {#if beside && inProject}
                <span class="p" title={inProject?.title} data-testid="desktop-project">{inProject?.text}</span>
              {/if}
              <span class="t tab-name" class:beside title={`${desktop.name} — Double-click to rename`}>{desktop.name}</span>
              {#if inProject && nameSaysIt && inProject.more > 0}
                <span class="more" title={inProject?.title}>+{inProject?.more}</span>
              {/if}
            {/if}
          </span>
        {/if}
        {@render mailMark()}
      </span>
      <MetaLine {phrases} lead={!host && localUpgrade && !needsLine ? hostLead : undefined}
        tail={host || home ? hostTail : needsLine && localUpgrade ? hostLead : undefined} tailAt={leadCount} />
      </span>
      {#if badges.length > 0 && !narrow}
        <ActivityBadges {badges} inert />
      {/if}
    </span>

    <!--
      Row buttons follow the pattern the card always had: a <span aria-hidden> with onmousedown and
      NO tabindex. A focusable descendant of a treeitem is an axe nested-interactive finding, and axe
      counts tabindex="-1" as focusable. Keyboard users have Delete on the row and Shift+F10 for the menu (the tree's keys).
      Hidden with opacity, not display, so a forced click (resetAppState) still has a box to hit.
    -->
    <span class="acts">
      <!-- The line that offers it may be the one a long name took. -->
      {#if narrow && upgrade?.phase === 'pending'}<UpgradeNow connectionKey={upgrade.connectionKey} />{/if}
      {#if onContextMenu}
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <span class="ib row-more" aria-hidden="true" title="More" onmousedown={openMenuFrom} onclick={(e) => e.stopPropagation()}>
          <RailIcon name="more" />
        </span>
      {/if}
      {#if canClose}
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <span
          class="ib card-close tab-close"
          aria-hidden="true"
          title="Close desktop"
          onmousedown={(e) => { e.stopPropagation(); e.preventDefault(); onClose(); }}
          onclick={(e) => e.stopPropagation()}
        >
          <RailIcon name="x" />
        </span>
      {/if}
    </span>
  {/if}
</div>

{#snippet mailMark()}
  <CountMark kind="message" size="small" inert count={mail} label={unreadWords(mail)}
    onopen={(el) => openMessages(mailIds, desktop.name, el)} />
{/snippet}

{#snippet hostTail()}
  {#if host}
    <HostTag label={host.label} title={host.title} state={host.state} color={host.color} upgrade={host.upgrade} early={host.early} quiet={host.quiet} offered={narrow} />
  {:else if home}
    <span class="home-host" title={home.title} data-testid="desktop-home-host">{home.label}</span>
  {/if}
{/snippet}

{#snippet hostLead()}
  {#if localUpgrade}
    <!-- This computer's own server upgraded live: the same status, on a local desktop that has no host tag. -->
    <span class="local-upgrade" data-upgrade={localUpgrade.phase} title={upgradeTooltip(localUpgrade)} data-testid="local-upgrade">
      {upgradeLabel(localUpgrade)}
      {#if localUpgrade.phase === 'pending' && !narrow}<UpgradeNow connectionKey={localUpgrade.connectionKey} />{/if}
    </span>
  {/if}
{/snippet}

<style>
  .local-upgrade {
    display: inline-flex;
    align-items: center;
    height: 1.5em;
    padding: 0 5px;
    border-radius: 4px;
    border: 1px solid var(--border-strong);
    color: var(--text-subtle);
    white-space: nowrap;
  }

  .local-upgrade[data-upgrade='upgraded'] {
    color: var(--st-done);
  }

  .card {
    position: relative;
    display: flex;
    /* A mouse drag picks the row up (DesktopTree); it must not select its text on the way. */
    -webkit-user-select: none;
    user-select: none;
    align-items: center;
    gap: 8px;
    min-height: 40px;
    margin: 1px 6px;
    padding: 6px;
    border-radius: 6px;
    border-left: 0 solid transparent;
    cursor: pointer;
    font-family: var(--font-ui);
    font-size: var(--fs-title);
    line-height: 1.35;
    color: var(--text-primary);
    outline: none;
  }

  .card:hover {
    background: var(--rail-hover);
  }

  .card:hover :global(.m) {
    color: var(--text-muted);
  }

  .card:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  /* Selection: the pane's own surface and an accent outline, like the active tab in the docs site's
     illustration. Attention is the badge, focus the 2px focus ring — three facts, three marks, none
     blended (§7.1). */
  .card.active {
    background: var(--surface-base);
    box-shadow: 0 0 0 1px color-mix(in srgb, var(--accent) 65%, transparent);
    --bdg-bg: var(--surface-base);
  }

  /* Lifted: the tree moves the desktop's block; the row carries the shadow and the accent edge. */
  .card.dragging {
    cursor: grabbing;
    background: var(--surface-base);
    box-shadow: 0 8px 22px rgba(0, 0, 0, 0.35), 0 0 0 1px var(--accent);
  }

  /* A process dragged over this desktop lands here on release. */
  .card.drop-target {
    box-shadow: inset 0 0 0 2px var(--accent);
    background: var(--rail-hover);
  }

  .chev {
    flex: none;
    width: 14px;
    height: 22px;
    margin-right: -4px;
    display: grid;
    place-items: center;
    color: var(--text-muted);
    border-radius: 3px;
    transition: transform 0.12s;
  }

  .chev.open {
    transform: rotate(90deg);
  }

  .chev:not(.none):hover {
    color: var(--text-primary);
    background: var(--surface-hover);
  }

  .card.collapsed {
    justify-content: center;
    min-height: 36px;
    padding: 2px 0;
  }

  /* The 48px rail: the tile is the row (§7.7). */
  .card.collapsed :global(.card-initials) {
    width: 32px;
    height: 32px;
  }

  .tx { flex: 1; }

  .tx, .pair {
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
  }

  .l1 {
    display: flex;
    align-items: baseline;
    min-width: 0;
  }

  .lead {
    flex: 1 1 auto;
    min-width: 0;
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    column-gap: 6px;
  }

  .p, .t {
    min-width: 0;
    max-width: 100%;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
    font-weight: 600;
  }

  .p { font-weight: 700; }

  /* After the project: the desktop's own name, readable and never the stronger of the two. */
  .t.beside, .card.active .t.beside, .more {
    font-size: var(--fs-meta);
    font-weight: 400;
    color: var(--text-muted);
  }

  /* At the line's end: the name gives way, and nothing else moves when it comes or goes. */
  .l1 :global(.count-mark) { margin: 0 0 0 auto; }
  /* The narrow rail: over the tile's top corner, its state badge keeping the bottom one. */
  .corner { position: absolute; top: 0; right: 1px; z-index: 1; display: flex; }
  .corner :global(.count-mark) { height: 12px; padding: 0 3px; gap: 2px; font-size: 10px; }

  .card.active .t {
    font-weight: 700;
  }

  /* ── A narrow list (rail-fit.ts), as in NodeRow.svelte ──
     A fixed height, whatever the state says: two lines, and one or two more under a project for the desktop's own name.
     The state is on what the names leave, and the hover says what is left out. */
  .card.narrow .pair {
    height: calc(2.7 * var(--fs-title) + 1px); /* two lines of the name */
    overflow: hidden;
  }
  .card.narrow.two-names .pair { height: calc(2.7 * var(--fs-title) + 1.35 * var(--fs-meta) + 1px); }
  .card.narrow.own-two .pair { height: calc(2.7 * var(--fs-title) + 2.7 * var(--fs-meta) + 1px); }
  /* Its colour says it; bold letters would cost `needs you` its last two. */
  .card.short-line :global(.sg.needs) { font-weight: 400; }
  .card.narrow .l1 { flex: none; }
  .card.narrow .lead { flex-flow: column nowrap; align-items: stretch; }
  /* Two lines of the project at most: how many more there are gives way first. */
  .card.narrow .p { flex: none; max-height: 2.7em; }
  .card.tall { gap: 4px; margin: 1px 2px; padding: 4px 3px; }
  .card.tall .chev { margin-right: -5px; }
  .card.tall .l1 :global(.count-mark) { position: absolute; left: 2px; bottom: 2px; gap: 1px; padding: 0 2px; font-size: min(calc(11 * var(--px)), 14px); }

  .card-rename-input {
    flex: 1;
    min-width: 0;
    padding: 0 4px;
    border: 1px solid var(--focus-ring);
    border-radius: 2px;
    background: var(--surface-base);
    color: var(--text-primary);
    font: inherit;
    font-weight: 600;
    outline: none;
  }

  .acts {
    display: flex;
    gap: 2px;
    flex: none;
    align-self: center;
    opacity: 0;
    transition: opacity 0.1s;
  }

  .card:hover .acts,
  .card:focus-within .acts {
    opacity: 1;
  }

  /* A narrow list has no room to keep free for buttons nobody sees: it cut the project to "ledge…". They lie over the
     row's lower end while the pointer is on it, and take no press while they are invisible. */
  .card.narrow .acts {
    position: absolute;
    right: 4px;
    bottom: 4px;
    align-items: center;
    padding-left: 4px;
    border-radius: 4px;
    background: linear-gradient(var(--rail-hover), var(--rail-hover)), var(--bdg-bg, var(--rail-bg));
    font-size: var(--fs-meta);
    pointer-events: none;
  }

  .card.narrow:hover .acts,
  .card.narrow:focus-within .acts {
    pointer-events: auto;
  }

  .ib {
    width: 22px;
    height: 22px;
    border-radius: 4px;
    display: grid;
    place-items: center;
    color: var(--text-muted);
  }

  .ib:hover {
    background: var(--surface-hover);
    color: var(--text-primary);
  }

  @media (prefers-reduced-motion: reduce) {
    .acts, .chev { transition: none; }
  }
</style>
