<script lang="ts">
  /**
   * One thing that runs in the background (a terminal shown nowhere, a command, a PowerShell job), drawn among the
   * docked terminals as one of them: the project in its own colour, the activity ring, the state badge, the hover card.
   * What differs is the mark: a drawing of what kind of work it is (WorkGlyph).
   *
   * As a miniature it shows the end of its output, or the whole screen of a terminal program; as an icon its name and
   * state only. Pressing it opens its output (a terminal is shown on this desktop); the menu holds the rest.
   *
   * Red is for what broke (`item.alarm`). Failed tests and lint findings say so in words, in the plain tone.
   */
  import { untrack } from 'svelte';
  import type { WorkEntry } from '$lib/stores/work-items.svelte';
  import { itemLines, itemOrb, itemState, jobTail, outputTail, WORK_KIND_LABEL, type WorkView } from '$lib/utils/work-items';
  import { backgroundCommands } from '$lib/stores/background-commands.svelte';
  import { backgroundJobs } from '$lib/stores/background-jobs.svelte';
  import { processPreview } from '$lib/stores/process-preview.svelte';
  import { humanClock } from '$lib/stores/human-clock.svelte';
  import { createHoverCard } from '$lib/utils/hover-card.svelte';
  import type { HoverRow } from '$lib/utils/dock-hover';
  import { agentFace } from '$lib/utils/dock-identity';
  import { miniatureOf } from '$lib/utils/preview-style';
  import { projectFace } from '$lib/utils/project-face';
  import WorkGlyph from './WorkGlyph.svelte';
  import ScreenMiniature from './ScreenMiniature.svelte';
  import StateOrb from './rail/StateOrb.svelte';
  import StateRing from './StateRing.svelte';
  import DockOpen from './DockOpen.svelte';
  import DockHoverCard from './DockHoverCard.svelte';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';

  interface Props {
    entry: WorkEntry;
    view: WorkView;
    /** The column is closed to a strip: the face alone. */
    collapsed?: boolean;
    /** The session a terminal's screen is read through, on its own host; undefined on this computer. */
    sessionManagerId?: string;
    tabIndex?: number;
    describedBy?: string;
    /** Missing when pressing it can show nothing (a terminal out of reach, or without a screen): the menu opens then. */
    onOpen?: () => void;
    menuItems: () => ContextMenuItem[];
  }

  let { entry, view, collapsed = false, sessionManagerId, tabIndex = 0, describedBy, onOpen, menuItems }: Props = $props();

  /** Output lines a miniature shows: what a glance takes in. */
  const LINES = 6;

  const item = $derived(entry.item);
  const mini = $derived(view === 'mini' && !collapsed);
  const line = $derived(itemLines(item, view));
  const face = $derived(item.project ? projectFace(item.project) : null);
  const orb = $derived(itemOrb(item));
  $effect(() => humanClock.acquire());
  const stateWords = $derived(itemState(item, humanClock.now));
  const kindLabel = $derived(item.agent ? agentFace(item.agent).label : WORK_KIND_LABEL[item.kind]);
  /** In the order it is drawn, so a spoken "click …" of what is read finds it. */
  const spoken = $derived((mini ? [line.lead, stateWords, line.about] : [line.lead, line.about, stateWords]).filter(Boolean).join(', '));
  const name = $derived(line.about ? `${line.lead}, ${line.about}` : line.lead);

  // A miniature reads its output while it is drawn, an icon never does.
  $effect(() => {
    if (!mini) return;
    const { source, ref } = item;
    return untrack(() => {
      if (source === 'terminal') return processPreview.watch(ref, sessionManagerId);
      if (source === 'job') return backgroundJobs.watch(ref);
      backgroundCommands.read(ref);
      return undefined;
    });
  });
  const preview = $derived(mini && item.source === 'terminal' ? processPreview.get(item.ref) : undefined);
  const screen = $derived(miniatureOf(preview?.screen));
  const tail = $derived.by((): string[] => {
    if (!mini) return [];
    if (item.source === 'command') return outputTail(backgroundCommands.outputOf(item.ref).items, LINES);
    if (item.source === 'job') return jobTail(backgroundJobs.outputOf(item.ref), LINES);
    return (preview?.lines ?? []).filter((l) => l.trim() !== '').slice(-LINES);
  });

  let el = $state<HTMLElement | undefined>(undefined);
  let openEl = $state<HTMLButtonElement | undefined>(undefined);
  const hover = createHoverCard(() => el, 'dock-hover');
  /** The badge and the menu stand out past the icon's box. */
  const OVERHANG = 17;
  const cardAnchor = $derived({
    top: hover.anchor.top - OVERHANG, left: hover.anchor.left - OVERHANG,
    right: hover.anchor.right + OVERHANG, bottom: hover.anchor.bottom + OVERHANG
  });
  const rows = $derived.by((): HoverRow[] => hover.open ? [
    { key: 'program', label: 'Command', value: item.commandLine },
    { key: 'state', label: 'State', value: stateWords, attention: item.needsUser || item.alarm },
    ...(item.asks ? [{ key: 'asks', label: 'Asks', value: item.asks, attention: true } as const] : []),
    ...(item.host ? [{ key: 'host', label: 'Host', value: item.host } as const] : []),
    { key: 'desktop', label: 'Desktop', value: item.source === 'terminal' ? 'On no desktop' : 'In the background' }
  ] : []);
  const identity = $derived({
    agent: item.agent, who: kindLabel, mark: face?.mark ?? agentFace(line.about ?? line.lead).mark, color: face?.color ?? null,
    lead: line.lead, leadKind: 'name' as const, branch: null, task: line.about
  });

  let menu = $state<{ x: number; y: number; items: ContextMenuItem[] } | null>(null);
  function press() {
    hover.cancel();
    if (onOpen) return onOpen();
    const r = el?.getBoundingClientRect();
    openMenu(r?.left ?? 0, r?.bottom ?? 0);
  }
  function openMenu(x: number, y: number) {
    hover.cancel();
    menu = { x, y, items: menuItems() };
  }
</script>

{#snippet menuButton()}
  <button
    type="button"
    class="work-menu"
    data-testid="dock-tile-menu"
    aria-label={`Menu for ${name}`}
    aria-haspopup="menu"
    onclick={(e) => {
      e.stopPropagation();
      const r = (e.currentTarget as HTMLElement).getBoundingClientRect();
      openMenu(r.left, r.bottom + 2);
    }}
  >⋯</button>
{/snippet}

{#snippet faceTile()}
  <div class="work-face">
    {#if !mini}<StateRing state={item.state} alert={item.needsUser ? 'hold' : undefined} still body glyph={false} announce={false} tooltip={false} />{/if}
    <WorkGlyph kind={item.kind} agent={item.agent} />
    {#if face}<span class="work-project" data-testid="dock-project" data-mark={face.mark} aria-hidden="true"></span>{/if}
    <span class="work-orb" data-testid="dock-icon-orb" data-orb={orb} aria-hidden="true"><StateOrb state={orb} flow={false} size={12} /></span>
    {#if !mini && !collapsed}{@render menuButton()}{/if}
  </div>
{/snippet}

<!-- Not a control itself: DockOpen is, over all of it, for the keyboard and for screen readers. -->
<!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
<div
  class="dock-work dock-card"
  data-testid="dock-work-item"
  data-view={collapsed ? 'strip' : view}
  data-kind={item.kind}
  data-source={item.source}
  data-process-id={item.id}
  data-state={item.ended === null ? 'running' : item.failed ? 'failed' : 'ended'}
  class:project={!!face}
  class:alarm={item.alarm}
  style:--project-color={face?.color ?? null}
  tabindex="-1"
  bind:this={el}
  onclick={press}
  onkeydown={(e) => {
    if (e.target !== openEl) return;
    if (e.key === 'Escape' && hover.open) { hover.cancel(); return; }
    if (e.key === 'ContextMenu' || (e.shiftKey && e.key === 'F10')) {
      e.preventDefault();
      const r = el?.getBoundingClientRect();
      openMenu(r ? r.right : 0, r ? r.top : 0);
    }
  }}
  oncontextmenu={(e) => { e.preventDefault(); openMenu(e.clientX, e.clientY); }}
  onpointerenter={(e) => hover.pointerEnter(e)}
  onpointerleave={() => hover.leave('anchor')}
  onpointerdown={() => hover.cancel()}
>
  <DockOpen label={`${kindLabel}: ${spoken}`} {tabIndex} describedBy={[hover.open ? hover.id : null, describedBy ?? null].filter(Boolean).join(' ') || undefined} bind:el={openEl} />
  {#if mini}
    <StateRing state={item.state} alert={item.needsUser ? 'hold' : undefined} still body glyph={false} announce={false} tooltip={false} />
    <div class="mini-head">
      {@render faceTile()}
      <span class="mini-text">
        <span class="mini-top">
          <span class="work-lead" data-testid="dock-work-lead">{line.lead}</span>
          <span class="work-state" class:needs={item.needsUser} data-testid="dock-work-state">{stateWords}</span>
        </span>
        {#if line.about}<span class="work-about" data-testid="dock-work-about">{line.about}</span>{/if}
      </span>
      {@render menuButton()}
    </div>
    {#if screen}
      <ScreenMiniature {screen} />
    {:else if tail.length > 0}
      <pre class="mini-output" aria-hidden="true" data-testid="dock-preview">{#each tail as text, i (i)}<span>{text}{'\n'}</span>{/each}</pre>
    {/if}
  {:else}
    {@render faceTile()}
    {#if !collapsed}
      <span class="work-lead" data-testid="dock-work-lead">{line.lead}</span>
      {#if line.about}<span class="work-about" data-testid="dock-work-about">{line.about}</span>{/if}
      <span class="work-state" class:needs={item.needsUser} data-testid="dock-work-state">{stateWords}</span>
    {/if}
  {/if}
</div>

{#if hover.open}
  <DockHoverCard id={hover.id} {identity} activity={item.state} {rows} anchor={cardAnchor} full={hover.full}
    onEnter={() => hover.enter('card')} onLeave={() => hover.leave('card')} />
{/if}
{#if menu}
  <ContextMenu items={menu.items} x={menu.x} y={menu.y} label={`${name} in the dock`} onClose={() => { menu = null; openEl?.focus(); }} />
{/if}

<style>
  .dock-work {
    position: relative;
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 3px;
    min-width: 0;
    padding: 6px 2px 4px;
    border-radius: 8px;
    cursor: pointer;
    user-select: none;
  }

  .dock-work:hover { background-color: var(--bg-hover, var(--bg-secondary)); }
  .dock-work:has(> :global(.dock-open:focus-visible)) { box-shadow: 0 0 0 2px var(--accent, #4a9eff); }

  .work-face {
    position: relative; /* StateRing anchors to this */
    isolation: isolate;
    --ring-body: var(--bg-primary);
    flex: none;
    width: 46px;
    height: 46px;
    box-sizing: border-box;
    border-radius: 13px;
    display: grid;
    place-items: center;
    background: var(--ring-body);
    border: 1px solid var(--border-color);
    color: var(--text-primary);
    font-size: calc(17 * var(--px));
  }

  .project .work-face {
    --ring-body: color-mix(in srgb, var(--project-color) 24%, var(--bg-primary));
    border-color: color-mix(in srgb, var(--project-color) 60%, transparent);
  }

  .alarm .work-face { border: 2px solid var(--st-error); }

  /* Whose work it is, in letters: the drawing took the project mark's place. */
  .work-project {
    position: absolute;
    left: -5px;
    bottom: -4px;
    min-width: calc(17 * var(--px));
    height: calc(15 * var(--px));
    padding: 0 2px;
    box-sizing: border-box;
    border-radius: 5px;
    display: grid;
    place-items: center;
    border: 1px solid var(--border-strong, var(--border-color));
    background: var(--bg-secondary);
    color: var(--text-muted);
    font-size: calc(9 * var(--px));
    font-weight: 700;
    line-height: 1;
    z-index: 6;
  }

  .work-project::before { content: attr(data-mark); }

  .work-orb {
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

  .work-menu {
    position: absolute;
    right: -6px;
    top: -6px;
    width: calc(20 * var(--px));
    height: calc(20 * var(--px));
    border-radius: 10px;
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: inherit;
    font-size: calc(11 * var(--px));
    line-height: 1;
    padding: 0;
    cursor: pointer;
    opacity: 0;
    z-index: 7;
  }

  .dock-work:hover .work-menu,
  .dock-work:focus-within .work-menu { opacity: 1; }

  @media (hover: none) {
    .work-menu { opacity: 1; }
  }

  .work-lead, .work-about, .work-state {
    max-width: 100%;
    overflow: hidden;
    text-align: center;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  /* Each line is as high as its own font says, and the middle one's room stays when it has nothing to say (as DockIcon). */
  .dock-work[data-view='icon'] > .work-lead { height: 1.25em; }
  .dock-work[data-view='icon'] > .work-about,
  .dock-work[data-view='icon'] > .work-state { height: 1.3em; }
  .dock-work[data-view='icon']:not(:has(> .work-about))::after { content: ''; font-size: var(--fs-label); height: 1.3em; }

  .work-lead { margin-top: 5px; font-size: var(--fs-meta); font-weight: 650; line-height: 1.25; color: var(--text-primary); }
  .work-about { font-size: var(--fs-label); line-height: 1.3; color: var(--text-primary); }
  .work-state { font-size: var(--fs-label); line-height: 1.3; font-variant-numeric: tabular-nums; color: var(--text-muted); }
  .work-state.needs { color: var(--tx-needs); font-weight: 600; }
  /* A finding is words, readable at a glance; red is for what broke. */
  .dock-work[data-state='failed'] .work-state { color: var(--text-primary); font-weight: 600; }
  .dock-work.alarm .work-state { color: var(--st-error); }

  /* The miniature: a card like the docked ones, its head one line of who and one of what. */
  .dock-work[data-view='mini'] {
    isolation: isolate;
    --ring-body: var(--bg-primary);
    align-items: stretch;
    gap: 6px;
    padding: 8px;
    background-color: var(--ring-body);
    border: 1px solid var(--border-color);
  }

  .dock-work[data-view='mini']:hover { --ring-body: var(--bg-hover, var(--bg-secondary)); }
  .dock-work[data-view='mini'].project { border-color: color-mix(in srgb, var(--project-color) 60%, transparent); }
  .dock-work[data-view='mini'].alarm { border-color: var(--st-error); }

  .mini-head { display: flex; align-items: center; gap: 10px; min-width: 0; }
  .dock-work[data-view='mini'] .work-face { width: 34px; height: 34px; border-radius: 9px; border-width: 1px; }
  .mini-text { flex: 1; min-width: 0; display: flex; flex-direction: column; }
  .mini-top { display: flex; align-items: baseline; gap: 8px; min-width: 0; }
  .mini-top .work-lead { flex: 1; margin-top: 0; text-align: left; font-size: calc(13 * var(--px)); }
  .mini-top .work-state { flex: none; max-width: 60%; }
  .mini-text .work-about { text-align: left; color: var(--text-muted); font-size: var(--fs-meta); }
  .dock-work[data-view='mini'] .work-menu { right: 3px; top: 3px; }

  /* The card is a column, where the miniature's own basis (100% of a card's row) would cut it to its least height. */
  .dock-work[data-view='mini'] > :global(.dock-view) { flex: none; }

  .mini-output {
    margin: 0;
    padding: 6px 7px;
    border-radius: 5px;
    background-color: var(--term-bg, rgba(0, 0, 0, 0.35));
    color: var(--term-fg, inherit);
    font-family: var(--font-mono, monospace);
    font-size: calc(9.5 * var(--px));
    line-height: 1.38;
    pointer-events: none;
  }

  /* A line of its own each, so a long one ends in an ellipsis and an empty one keeps its height. */
  .mini-output span {
    display: block;
    height: 1.38em;
    white-space: pre;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .dock-work[data-view='strip'] { padding: 5px 0; }
  .dock-work[data-view='strip'] .work-face { width: 28px; height: 28px; border-radius: 8px; }
</style>
