<script lang="ts">
  /**
   * One terminal in a COMPACT dock column: an icon about the size of a phone app's, for work you
   * only need to keep an eye on.
   *
   * - The project: its letters in its own colour, inside the activity ring (StateRing, the app's one vocabulary for
   *   "what is it doing"). Who works there is a small tag on the corner: the agent's mark, or the
   *   drawing of what kind of work a plain terminal runs (docked-kind.ts). Without a project the icon is that mark itself.
   * - Under it the project, what it is about, and what it is doing with for how long (process-line.ts, the words every
   *   list uses). CPU and memory are in the hover card.
   * - On its corner, what waits, each an icon and a count (CountMark, the mark every view draws): questions it asks
   *   you, and messages its agent has not read; pressing one opens them. Then its own status badges, in its own
   *   words (activity_report / OSC 7501).
   * - One status mark for the most urgent state (dockStatusMark): needs input, gone quiet, failed,
   *   lost, exited — with its words as the caption and in the tooltip.
   *
   * A click (or Enter) brings the terminal forward; the long-press/right-click/⋯ menu moves it to
   * another column. The hover card carries everything else, and it is the ONLY hover surface: no
   * native `title` on the icon, its badges or its ⋯ — a browser tooltip drawn over the card was the
   * "two hover effects overlap" report. Names reach assistive tech through aria-label.
   */
  import type { DesktopProcess } from '$lib/types/desktop';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { processSuspension } from '$lib/stores/process-suspension.svelte';
  import { interruptions } from '$lib/stores/interruptions.svelte';
  import { processMessages } from '$lib/stores/process-messages.svelte';
  import { asksWaiting, openMessages, terminalIdsOf, usageOf } from '$lib/stores/terminal-marks';
  import { openSurfaceInPanel, openPostInColumn } from '$lib/utils/post-open';
  import { unreadWords } from '$lib/utils/unread-messages';
  import CountMark from './marks/CountMark.svelte';
  import { humanClock } from '$lib/stores/human-clock.svelte';
  import { lineDetail, stateText } from '$lib/utils/process-line';
  import { outcomeAlerts } from '$lib/utils/run-outcome';
  import { projectFace } from '$lib/utils/project-face';
  import { INTERRUPTION_LABEL, processHoverRows, processIdentity, processInBackground, processLineOf, processListName, processRingFlow, processRingState, processStateLine } from '$lib/stores/process-identity';
  import type { AgentChatSlot } from '$lib/stores/desktop-overlay.svelte';
  import { chatNeedsClock } from '$lib/stores/ai-chat.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { createHoverCard } from '$lib/utils/hover-card.svelte';
  import { asksWords, markHoverRows, dockFigures, dockOrb, dockRingAlert, dockStatusBadges, dockStatusMark, orbSaysStatus } from '$lib/utils/dock-tile';
  import { dockedKind } from '$lib/stores/docked-kind';
  import WorkGlyph from './WorkGlyph.svelte';
  import StateOrb from './rail/StateOrb.svelte';
  import StateRing from './StateRing.svelte';
  import ConsoleIcon from './ConsoleIcon.svelte';
  import { consoleLink, isConsole } from '$lib/stores/console-identity';
  import DockOpen from './DockOpen.svelte';
  import DockHoverCard from './DockHoverCard.svelte';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';

  interface Props {
    process: DesktopProcess;
    /** What tells it from another icon that reads the same (process-line.ts `tellApart`). */
    twin?: string;
    /** A panel of this command is a tile of its own: the card goes by the program's name (pane-tabs). */
    besidePanels?: boolean;
    isForeground: boolean;
    executing: boolean;
    hasError?: boolean;
    chat?: AgentChatSlot;
    desktopName?: string;
    dragging?: boolean;
    tabIndex?: number;
    describedBy?: string;
    onUndock: () => void;
    menuItems: () => ContextMenuItem[];
  }

  let {
    process, twin, besidePanels = false, isForeground, executing, hasError = false, chat, desktopName, dragging = false,
    tabIndex = 0, describedBy, onUndock, menuItems
  }: Props = $props();

  // Its launch line (`cdsp -c`) is no name: such a terminal goes by its project, as on its rail row.
  const identity = $derived(processIdentity(process, chat, { besidePanels }));
  const kind = $derived(dockedKind(process));
  const ringState = $derived(processRingState(process, { chat, executing }));
  /** Whether the working light turns: while the terminal's activity flows (activity-flow.svelte.ts). */
  const ringFlow = $derived(processRingFlow(process, ringState));
  const activityId = $derived(process.daemonProcessId ?? process.id);
  const daemon = $derived(processActivity.get(activityId));
  const interrupted = $derived(interruptions.forOwner(process.id));

  $effect(() => {
    if (!chat || !chatNeedsClock(chat.session)) return;
    return activityClock.acquire();
  });

  const status = $derived(dockStatusMark({
    state: ringState,
    exited: process.state === 'exited',
    exitCode: process.exitCode,
    exitOutcome: process.exitOutcome,
    interrupted: interrupted ? INTERRUPTION_LABEL[interrupted] ?? interrupted : undefined,
    suspended: process.state !== 'exited' && processSuspension.isSuspended(process.daemonProcessId),
    hasError
  }));

  const usage = $derived(usageOf(process.daemonProcessId));
  const waiting = $derived(asksWaiting(process));
  const asks = $derived(waiting.count);
  const mailIds = $derived(terminalIdsOf(process));
  const unread = $derived(processMessages.unread(mailIds));

  /** The oldest question waiting, where its kind is answered: the panel. */
  function openAsk(from: HTMLElement) {
    hover.cancel();
    if (waiting.posts[0]) openPostInColumn(waiting.posts[0], { from });
    else if (waiting.surfaces[0]) openSurfaceInPanel(waiting.surfaces[0], { from });
  }

  const ringAlert = $derived(dockRingAlert({ asks, fresh: waiting.fresh, status: status?.key }));
  /** Its state in the shapes every other surface draws (Decision 8), as a badge at the face's lower right. */
  /** Working only for its agent's background work (the daemon's `phase`): the slow, dimmed ring and orb, never a live turn's. */
  const inBackground = $derived(ringState === 'working' && processInBackground(process));

  const badges = $derived(dockStatusBadges({ status: daemon?.badges ?? [] }));
  const figures = $derived(dockFigures({ cpuPercent: usage?.cpuPercent, rssBytes: usage?.rssBytes }));
  /** Every mark in words: the accessible name, and the menu's lines for a touch screen, which has no hover. */
  const words = $derived([...(asks ? [asksWords(asks)] : []), ...(unread ? [unreadWords(unread)] : []), ...badges.map((b) => b.title), ...figures.map((b) => b.title)]);

  const line = $derived(processLineOf(process, chat, { besidePanels }));
  const name = $derived(process.type === 'agent' ? line.about ?? line.lead : processListName(process, chat));
  const face = $derived(line.leadIsProject ? projectFace(line.lead) : null);
  const detail = $derived(lineDetail(line, twin));
  $effect(() => humanClock.acquire());
  const stateSaid = $derived(processStateLine(process, ringState, humanClock.now));
  const orb = $derived(dockOrb({ state: stateSaid.word === 'quiet' ? 'stalled' : ringState, exited: process.state === 'exited', exitCode: process.exitCode === 0 || outcomeAlerts(process.exitOutcome) ? process.exitCode : undefined, agent: identity.agent !== null, background: inBackground }));
  const needsYou = $derived(status?.key === 'needs-input');
  /** The state in words: a loss, a failure or an end says its own; else what it is doing and for how long. */
  const stateWords = $derived(status && !['needs-input', 'stalled', 'disconnected', 'suspended'].includes(status.key) ? status.label : stateText(stateSaid));
  const accessibleName = $derived(
    `${identity.console ? '' : `${identity.who}: `}${line.lead}${detail.text ? `, ${detail.text}` : ''}${detail.beside ? `, ${detail.beside}` : ''} — ${stateWords}`
    + (words.length ? `; ${words.join(', ')}` : '')
  );

  let iconEl = $state<HTMLElement | undefined>(undefined);
  let openEl = $state<HTMLButtonElement | undefined>(undefined);
  // Brief first (the why-line at ~100 ms), the whole card once the pointer rests.
  const hover = createHoverCard(() => iconEl, 'dock-hover', { brief: true });
  $effect(() => {
    if (dragging) hover.cancel();
  });
  /** The status mark and badges stand out past the icon's box (up to 17px); the card is placed clear of them too. */
  const BADGE_OVERHANG = 17;
  const cardAnchor = $derived({
    top: hover.anchor.top - BADGE_OVERHANG,
    left: hover.anchor.left - BADGE_OVERHANG,
    right: hover.anchor.right + BADGE_OVERHANG,
    bottom: hover.anchor.bottom + BADGE_OVERHANG
  });
  const hoverRows = $derived(hover.open
    ? [...processHoverRows(process, { identity, state: ringState, chat, desktopName }), ...markHoverRows({ asks, unread, figures })]
    : []);

  let menu = $state<{ x: number; y: number; items: ContextMenuItem[] } | null>(null);
  function openMenu(x: number, y: number) {
    hover.cancel();
    menu = { x, y, items: [...figures.map((b) => ({ label: b.title, disabled: true, action: () => {} })), ...menuItems()] };
  }
</script>

<!-- Not a control itself: DockOpen is, over all of it, for the keyboard and for screen readers. -->
<!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
<div
  class="dock-icon dock-card"
  data-testid="dock-card"
  data-view="compact"
  data-process-type={process.type}
  data-process-id={process.id}
  data-agent={identity.agent}
  data-status={status?.key ?? null}
  class:foreground={isForeground}
  class:exited={process.state === 'exited'}
  class:project={!!face}
  style:--project-color={face?.color ?? null}
  tabindex="-1"
  bind:this={iconEl}
  onclick={onUndock}
  onkeydown={(e) => {
    if (e.target !== openEl) return;
    if (e.key === 'Escape' && hover.open) { hover.cancel(); return; }
    if (e.key === 'ContextMenu' || (e.shiftKey && e.key === 'F10')) {
      e.preventDefault();
      const r = iconEl?.getBoundingClientRect();
      openMenu(r ? r.right : 0, r ? r.top : 0);
    }
  }}
  oncontextmenu={(e) => { e.preventDefault(); openMenu(e.clientX, e.clientY); }}
  onpointerenter={(e) => hover.pointerEnter(e)}
  onpointerleave={() => hover.leave('anchor')}
  onpointerdown={() => hover.cancel()}
>
  <DockOpen label={accessibleName} {tabIndex} describedBy={[hover.open ? hover.id : null, describedBy ?? null].filter(Boolean).join(' ') || undefined} bind:el={openEl} />
  <div class="icon-face">
    <StateRing state={ringState} alert={ringAlert} background={inBackground} flow={ringFlow} body glyph={false} announce={false} tooltip={false} />
    {#if isConsole(process)}<span class="icon-console"><ConsoleIcon state={orb} link={consoleLink(process)} size="28px" /></span>{:else}
    <span class="icon-mark" class:drawn={kind && !face} data-testid="dock-project" data-mark={face?.mark ?? identity.mark} aria-hidden="true">{#if kind && !face}<WorkGlyph {kind} />{/if}</span>
    <span class="icon-agent" class:only={!face} class:drawn={kind} data-testid="dock-mark" data-agent={identity.agent} data-mark={identity.mark} aria-hidden="true">{#if kind && face}<WorkGlyph {kind} />{/if}</span>
    {/if}
    {#if status && !orbSaysStatus(status.key)}
      <span class="icon-status" data-testid="dock-icon-status" data-tone={status.tone} aria-hidden="true">{status.icon}</span>
    {/if}
    {#if !isConsole(process)}
      <span class="icon-orb" data-testid="dock-icon-orb" data-orb={orb} aria-hidden="true">
        <StateOrb state={orb} flow={orb === 'working' && (ringFlow ?? true)} size={12} />
      </span>
    {/if}
    <button
      type="button"
      class="icon-menu"
      data-testid="dock-tile-menu"
      aria-label={`Menu for ${name}`}
      aria-haspopup="menu"
      onclick={(e) => {
        e.stopPropagation();
        const r = (e.currentTarget as HTMLElement).getBoundingClientRect();
        openMenu(r.left, r.bottom + 2);
      }}
    >⋯</button>
  </div>
  <span class="icon-badges">
    <!-- No native tooltips: the hover card says the words (its Questions and Messages rows). -->
    <CountMark kind="question" size="small" count={asks} label={asksWords(asks)} onopen={openAsk} quiet testid="dock-icon-asks" />
    <CountMark kind="message" size="small" count={unread} label={unreadWords(unread)} quiet
      onopen={(el) => { hover.cancel(); openMessages(mailIds, name, el); }} />
    {#each badges as b (b.text)}
      <span class="icon-badge" data-kind={b.kind} data-testid="dock-icon-badge" aria-hidden="true">{b.text}</span>
    {/each}
  </span>
  <span class="icon-lead" data-testid="dock-icon-caption">{line.lead}</span>
  {#if detail.text || detail.beside}<span class="icon-about" class:branch={detail.isBranch} data-testid="dock-icon-about">{[detail.text, detail.beside].filter(Boolean).join(' · ')}</span>{/if}
  <span class="icon-state" data-testid="dock-icon-state" class:needs={needsYou}>{stateWords}</span>
  <span class="sr-only" role="status">{line.lead}: {status?.label ?? ACTIVITY_STATE_LABEL[ringState]}</span>
</div>

{#if hover.open}
  <DockHoverCard id={hover.id} {identity} activity={ringState} rows={hoverRows} anchor={cardAnchor}
    why={daemon?.why} full={hover.full}
    onEnter={() => hover.enter('card')} onLeave={() => hover.leave('card')} />
{/if}
{#if menu}
  <ContextMenu items={menu.items} x={menu.x} y={menu.y} label={`${name} in the dock`} onClose={() => { menu = null; openEl?.focus(); }} />
{/if}

<style>
  .dock-icon {
    position: relative;
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 3px;
    padding: 6px 2px 4px;
    border-radius: 8px;
    cursor: pointer;
    user-select: none;
    min-width: 0;
  }

  .dock-icon:hover { background-color: var(--bg-hover, var(--bg-secondary)); }
  .dock-icon:has(> :global(.dock-open:focus-visible)) { box-shadow: 0 0 0 2px var(--accent, #4a9eff); }
  .dock-icon.exited { opacity: 0.6; }

  .icon-face {
    position: relative; /* StateRing anchors to this */
    /* The ring's light is drawn behind the content, under a copy of this background (StateRing `body`). */
    isolation: isolate;
    --ring-body: var(--bg-primary);
    width: 46px;
    height: 46px;
    border-radius: 13px;
    display: grid;
    place-items: center;
    background: var(--ring-body);
    border: 1px solid var(--border-color);
  }

  .dock-icon.foreground .icon-face { border-color: var(--accent, #4a9eff); }

  .dock-icon.project .icon-face {
    --ring-body: color-mix(in srgb, var(--project-color) 24%, var(--bg-primary));
    border-color: color-mix(in srgb, var(--project-color) 60%, transparent);
  }

  .icon-mark {
    font-size: 17px;
    font-weight: 600;
  }

  /* Who works there: small and neutral, so the project's colour is the only one on the icon. */
  .icon-agent {
    position: absolute;
    left: -5px;
    bottom: -4px;
    min-width: 17px;
    height: 15px;
    padding: 0 2px;
    box-sizing: border-box;
    border-radius: 5px;
    display: grid;
    place-items: center;
    border: 1px solid var(--border-strong, var(--border-color));
    background: var(--bg-secondary);
    color: var(--text-muted);
    font-size: 9px;
    font-weight: 700;
    line-height: 1;
    z-index: 6;
  }

  .icon-agent::before { content: attr(data-mark); }
  .icon-agent.only { display: none; }

  .icon-mark::before { content: attr(data-mark); }

  .icon-console { display: grid; place-items: center; width: 100%; height: 100%; }

  /* A drawing of the kind of work, in place of the letters. */
  .icon-mark.drawn::before,
  .icon-agent.drawn::before { content: none; }
  .icon-mark.drawn { width: 100%; height: 100%; display: grid; place-items: center; }
  .icon-agent :global(svg) { width: 11px; height: 11px; stroke-width: 2.2; }

  .icon-status {
    position: absolute;
    left: -5px;
    top: -5px;
    min-width: 17px;
    height: 17px;
    border-radius: 9px;
    display: grid;
    place-items: center;
    font-size: 10px;
    font-weight: 700;
    color: #fff;
    background: var(--fg-muted);
    border: 2px solid var(--bg-secondary);
    z-index: 6;
  }

  /* The state badge (Decision 8): lower right, on a disc of the column's colour so it reads over the face's border. */
  .icon-orb {
    position: absolute;
    right: -5px;
    bottom: -5px;
    width: 16px;
    height: 16px;
    border-radius: 50%;
    display: grid;
    place-items: center;
    background: var(--bg-secondary);
    z-index: 6;
    pointer-events: none;
  }

  .icon-status[data-tone='attention'] { background: var(--accent-orange); }
  .icon-status[data-tone='error'] { background: var(--accent-red, #d9534f); }
  .icon-status[data-tone='warning'] { background: var(--accent-yellow, #c99a00); color: #000; }

  .icon-badges {
    position: absolute;
    /* Out past the face, over the column's own margin: the marks must not cover who it is. */
    right: max(1px, calc(50% - 40px));
    top: -2px;
    display: flex;
    flex-direction: column;
    align-items: flex-end;
    gap: 2px;
    z-index: 6;
    pointer-events: auto;
  }

  .icon-badge {
    max-width: 64px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-size: 9px;
    line-height: 13px;
    padding: 0 4px;
    border-radius: 7px;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    color: var(--text-primary, inherit);
  }

  .icon-menu {
    position: absolute;
    right: -6px;
    bottom: -6px;
    width: 20px;
    height: 20px;
    border-radius: 10px;
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: inherit;
    font-size: 11px;
    line-height: 1;
    padding: 0;
    cursor: pointer;
    opacity: 0;
    z-index: 7;
  }

  /* Shown on hover and focus; always on a touch screen, where there is no hover. */
  .dock-icon:hover .icon-menu,
  .dock-icon:focus-within .icon-menu,
  .icon-menu:focus-visible { opacity: 1; }

  @media (hover: none) {
    .icon-menu { opacity: 1; }
  }

  .icon-lead,
  .icon-about,
  .icon-state {
    max-width: 100%;
    overflow: hidden;
    text-align: center;
  }

  /* Each line is as high as its own font says: a sign from another font (a title's ✳) must not make it higher. */
  .icon-lead {
    margin-top: 5px;
    font-size: var(--fs-meta);
    font-weight: 650;
    line-height: 1.25;
    height: 1.25em;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--text-primary);
  }

  .icon-about {
    font-size: var(--fs-label);
    line-height: 1.3;
    height: 1.3em;
    white-space: nowrap;
    text-overflow: ellipsis;
    /* What tells one from the next of its project: read before the state under it. */
    color: var(--text-primary);
  }

  .icon-about.branch::before { content: '⎇ '; }

  /* With nothing to say there, its room stays, below the state: a name that comes or goes moves no icon under it. */
  .dock-icon:not(:has(> .icon-about))::after {
    content: '';
    font-size: var(--fs-label);
    height: 1.3em;
  }

  .icon-state {
    font-size: var(--fs-label);
    line-height: 1.3;
    height: 1.3em;
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
    text-overflow: ellipsis;
    color: var(--text-muted);
  }

  .icon-state.needs { color: var(--tx-needs); font-weight: 600; }

  .sr-only {
    position: absolute; width: 1px; height: 1px; padding: 0; margin: -1px;
    overflow: hidden; clip: rect(0, 0, 0, 0); white-space: nowrap; border: 0;
  }
</style>
