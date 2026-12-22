<script lang="ts">
  /**
   * One terminal in a COMPACT dock column: an icon about the size of a phone app's, for work you
   * only need to keep an eye on.
   *
   * - The process's kind (its mark: the agent's, else the program's monogram) inside the activity
   *   ring (StateRing, the app's one vocabulary for "what is it doing").
   * - On its corner, what waits, each an icon and a count (CountMark, the mark every view draws): questions it asks
   *   you, and messages its agent has not read; pressing one opens them. Then its own status badges, in its own
   *   words (activity_report / OSC 7501).
   * - Under it, apart from those: CPU and memory, each beside its icon, when the daemon measured them.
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
  import { interviewPopup } from '$lib/stores/interview-popup.svelte';
  import { processMessages } from '$lib/stores/process-messages.svelte';
  import { asksWaiting, openMessages, terminalIdsOf, usageOf } from '$lib/stores/terminal-marks';
  import { openPostInColumn } from '$lib/utils/post-open';
  import { unreadWords } from '$lib/utils/unread-messages';
  import CountMark from './marks/CountMark.svelte';
  import MarkIcon from './marks/MarkIcon.svelte';
  import { INTERRUPTION_LABEL, processHoverRows, processIdentity, processInBackground, processListName, processRingFlow, processRingState } from '$lib/stores/process-identity';
  import type { AgentChatSlot } from '$lib/stores/desktop-overlay.svelte';
  import { chatNeedsClock } from '$lib/stores/ai-chat.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { createHoverCard } from '$lib/utils/hover-card.svelte';
  import { asksWords, markHoverRows, dockFigures, dockOrb, dockRingAlert, dockStatusBadges, dockStatusMark, orbSaysStatus } from '$lib/utils/dock-tile';
  import StateOrb from './rail/StateOrb.svelte';
  import StateRing from './StateRing.svelte';
  import DockHoverCard from './DockHoverCard.svelte';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';

  interface Props {
    process: DesktopProcess;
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
    process,
    besidePanels = false, isForeground, executing, hasError = false, chat, desktopName, dragging = false,
    tabIndex = 0, describedBy, onUndock, menuItems
  }: Props = $props();

  // Its launch line (`cdsp -c`) is no name: such a terminal goes by its project, as on its rail row.
  const name = $derived(processListName(process, chat));
  const identity = $derived(processIdentity(process, chat, { besidePanels }));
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
    interrupted: interrupted ? INTERRUPTION_LABEL[interrupted] ?? interrupted : undefined,
    suspended: process.state !== 'exited' && processSuspension.isSuspended(process.daemonProcessId),
    hasError
  }));

  const usage = $derived(usageOf(process.daemonProcessId));
  const waiting = $derived(asksWaiting(process));
  const asks = $derived(waiting.count);
  const mailIds = $derived(terminalIdsOf(process));
  const unread = $derived(processMessages.unread(mailIds));

  /** The oldest question waiting, where its kind is answered: the post column, or (an old host) its popup. */
  function openAsk(from: HTMLElement) {
    hover.cancel();
    if (waiting.posts[0]) void openPostInColumn(waiting.posts[0]);
    else if (waiting.surfaces[0]) interviewPopup.open(waiting.surfaces[0], from);
  }

  const ringAlert = $derived(dockRingAlert({ asks, status: status?.key }));
  /** Its state in the shapes every other surface draws (Decision 8), as a badge at the face's lower right. */
  /** Working only for its agent's background work (the daemon's `phase`): the slow, dimmed ring and orb, never a live turn's. */
  const inBackground = $derived(ringState === 'working' && processInBackground(process));
  const orb = $derived(dockOrb({ state: ringState, exited: process.state === 'exited', exitCode: process.exitCode, agent: identity.agent !== null, background: inBackground }));

  const badges = $derived(dockStatusBadges({ status: daemon?.badges ?? [] }));
  const figures = $derived(dockFigures({ cpuPercent: usage?.cpuPercent, rssBytes: usage?.rssBytes }));
  /** Every mark in words: the accessible name, and the menu's lines for a touch screen, which has no hover. */
  const words = $derived([...(asks ? [asksWords(asks)] : []), ...(unread ? [unreadWords(unread)] : []), ...badges.map((b) => b.title), ...figures.map((b) => b.title)]);

  // The label is always its name, so two waiting agents stay told apart (Decision 8); its state goes on the line
  // under it, in place of CPU and memory (which the hover card keeps).
  const caption = $derived(identity.leadKind === 'project' ? identity.lead : name);
  const needsYou = $derived(status?.key === 'needs-input');
  const accessibleName = $derived(
    `${name}${identity.leadKind === 'project' && identity.lead !== name ? `, ${identity.lead}` : ''} — ${status?.label ?? ACTIVITY_STATE_LABEL[ringState]}`
    + (words.length ? `; ${words.join(', ')}` : '')
  );

  let iconEl = $state<HTMLElement | undefined>(undefined);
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
  class:agent={identity.color !== null}
  style:--agent-color={identity.color}
  role="button"
  tabindex={tabIndex}
  aria-label={accessibleName}
  aria-describedby={[hover.open ? hover.id : null, describedBy ?? null].filter(Boolean).join(' ') || undefined}
  bind:this={iconEl}
  onclick={onUndock}
  onkeydown={(e) => {
    if (e.key === 'Escape' && hover.open) { hover.cancel(); return; }
    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); onUndock(); }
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
  <div class="icon-face">
    <StateRing state={ringState} alert={ringAlert} background={inBackground} flow={ringFlow} body glyph={false} announce={false} tooltip={false} />
    <span class="icon-mark" data-testid="dock-mark" data-mark={identity.mark} aria-hidden="true"></span>
    {#if status && !orbSaysStatus(status.key)}
      <span class="icon-status" data-testid="dock-icon-status" data-tone={status.tone} aria-hidden="true">{status.icon}</span>
    {/if}
    <span class="icon-orb" data-testid="dock-icon-orb" data-orb={orb} aria-hidden="true">
      <StateOrb state={orb} flow={orb === 'working' && (ringFlow ?? true)} size={12} />
    </span>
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
  <span class="icon-caption" data-testid="dock-icon-caption" class:needs={needsYou}>{caption}</span>
  <!-- Its line is always there, so a figure arriving moves nothing. A state that has a word takes it. -->
  <span class="icon-figures" data-testid="dock-icon-figures" aria-hidden="true">
    {#if status}
      <span class="figure state-line" class:needs={needsYou} data-testid="dock-icon-state">{status.label}</span>
    {:else}
      {#each figures as f (f.kind)}
        <span class="figure" data-kind={f.kind}><MarkIcon kind={f.kind === 'cpu' ? 'cpu' : 'memory'} size={11} />{f.text}</span>
      {/each}
    {/if}
  </span>
  <span class="sr-only" role="status">{name}: {status?.label ?? ACTIVITY_STATE_LABEL[ringState]}</span>
</div>

{#if hover.open}
  <DockHoverCard id={hover.id} {identity} activity={ringState} rows={hoverRows} anchor={cardAnchor}
    why={daemon?.why} full={hover.full}
    onEnter={() => hover.enter('card')} onLeave={() => hover.leave('card')} />
{/if}
{#if menu}
  <ContextMenu items={menu.items} x={menu.x} y={menu.y} label={`${name} in the dock`} onClose={() => { menu = null; iconEl?.focus(); }} />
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
  .dock-icon:focus-visible { outline: none; box-shadow: 0 0 0 2px var(--accent, #4a9eff); }
  .dock-icon.exited { opacity: 0.6; }

  .icon-face {
    position: relative; /* StateRing anchors to this */
    /* The ring's light is drawn behind the content, under a copy of this background (StateRing `body`). */
    isolation: isolate;
    --ring-body: var(--bg-primary);
    width: 52px;
    height: 52px;
    border-radius: 14px;
    display: grid;
    place-items: center;
    background: var(--ring-body);
    border: 1px solid var(--border-color);
  }

  .dock-icon.foreground .icon-face { border-color: var(--accent, #4a9eff); }

  .dock-icon.agent .icon-face {
    --ring-body: color-mix(in srgb, var(--agent-color) 22%, var(--bg-primary));
    border-color: color-mix(in srgb, var(--agent-color) 60%, transparent);
  }

  .icon-mark {
    font-size: 17px;
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.02em;
  }

  .icon-mark::before { content: attr(data-mark); }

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
    right: max(1px, calc(50% - 43px));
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

  .icon-figures {
    display: flex;
    justify-content: center;
    gap: 6px;
    max-width: 100%;
    height: 13px;
    overflow: hidden;
    font-size: 10px;
    line-height: 13px;
    font-variant-numeric: tabular-nums;
    color: var(--text-muted);
  }

  .figure {
    --mark-cut: var(--bg-secondary);
    display: inline-flex;
    align-items: center;
    gap: 2px;
    white-space: nowrap;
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

  .icon-caption {
    max-width: 100%;
    font-size: 10px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--fg-muted);
    text-align: center;
  }

  /* Needs-you: the name turns amber and bold, and the line under it says so (Decision 8). */
  .icon-caption.needs { color: var(--state-needs); font-weight: 600; }
  .state-line { color: var(--fg-muted); }
  .state-line.needs { color: var(--state-needs); }

  .sr-only {
    position: absolute; width: 1px; height: 1px; padding: 0; margin: -1px;
    overflow: hidden; clip: rect(0, 0, 0, 0); white-space: nowrap; border: 0;
  }
</style>
