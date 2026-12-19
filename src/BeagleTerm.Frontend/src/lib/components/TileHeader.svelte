<script lang="ts">
  /**
   * One header row per tile (core-state UI, Decision 2): who and what on the left — the state orb, the name, a state
   * word only for the states that ask for a look, the mail mark — and where on the right — `project ⎇ branch`, the
   * directory, the machine — then the controls, which recede: the hover row (Stop, Fullscreen, splits, Dock) fades in
   * on hover or keyboard focus, `⋯` and `✕` rest at 60 %. Identity text is always at full opacity.
   *
   * Under 440 px it takes two lines (a container query on the host row, `.tile-row`): the orb, name, state and
   * controls, then the whole right group. The host row is the drag handle, the focus target and the group.
   */
  import type { Snippet } from 'svelte';
  import StateOrb from './rail/StateOrb.svelte';
  import PlaceCwd from './PlaceCwd.svelte';
  import type { PlaceView } from '$lib/stores/process-identity';
  import type { MachineLabel, TileState } from '$lib/utils/tile-header';

  interface Props {
    name: string;
    /** The name's tooltip: the full command line, and the program's own title when it says more. */
    nameTitle?: string;
    headerState: TileState;
    /** The view's kind glyph in place of the orb (a folder, a file, a page): no state. */
    glyph?: string;
    place?: PlaceView | null;
    project?: { project: string | null; branch: string | null; branchTitle: string | null } | null;
    machine?: MachineLabel | null;
    desktopId?: string | null;
    ownerProcessId?: string | null;
    cwdTestId?: string;
    /** State badges after the state word (read-only, recovered, a dismissed stop). */
    badges?: Snippet;
    mail?: Snippet;
    /** A chip that is state (Checks), shown whenever it exists. */
    status?: Snippet;
    /** The hover row: revealed on hover or focus-within, always in the tab order. */
    hover?: Snippet;
    /** `⋯` and `✕`, always drawn. */
    trailing?: Snippet;
  }

  let {
    name, nameTitle, headerState, glyph, place = null, project = null, machine = null,
    desktopId = null, ownerProcessId = null, cwdTestId = 'pty-cwd', badges, mail, status, hover, trailing
  }: Props = $props();

  let cwdSlot: { showCard(): void } | undefined = $state();
  /** `⋯ → Location…`: the place card, from the menu. */
  export function showPlaceCard() {
    cwdSlot?.showCard();
  }
</script>

<!-- The host draws the row itself (`.tile-row`, global.css): its focus, drag and keyboard handling are its own. -->
<div class="th-left">
  <span class="orb-slot" title={headerState.word ?? headerState.label} aria-hidden="true">
    {#if glyph}<span class="glyph">{glyph}</span>{:else}<StateOrb state={headerState.orb} flow={headerState.orb === 'working'} size={14} />{/if}
  </span>
  <span class="name" data-testid="pane-name" title={nameTitle}>{name}</span>
  {#if headerState.word}
    <span class="state-word" data-tone={headerState.tone} data-testid="tile-state-word">{headerState.word}</span>
  {:else if !glyph}
    <span class="visually-hidden">{headerState.label}</span>
  {/if}
  {@render badges?.()}
  {@render mail?.()}
</div>
<div class="th-right">
  {#if project?.project || project?.branch}
    <span class="project">
      {#if project.project}<span class="project-name" data-testid="pane-project">{project.project}</span>{/if}
      {#if project.branch}<span class="branch" data-testid="pane-branch" title={project.branchTitle ?? undefined}><span aria-hidden="true">⎇</span> {project.branch}</span>{/if}
    </span>
  {/if}
  {#if place}
    <PlaceCwd bind:this={cwdSlot} {place} {desktopId} {ownerProcessId} hostLine={machine?.title ?? null} testId={cwdTestId} />
  {/if}
  {#if machine}
    <span class="machine" class:chip={machine.chip} data-testid="pty-host" title={machine.title}>{machine.text}</span>
  {/if}
</div>
<div class="th-controls">
  {@render status?.()}
  {#if hover}<span class="hover-row pane-reveal">{@render hover()}</span>{/if}
  {@render trailing?.()}
</div>

<style>
  .th-left {
    display: flex;
    align-items: center;
    gap: 8px;
    min-width: 0;
    flex: 0 1 auto;
  }
  .orb-slot { display: inline-flex; align-items: center; justify-content: center; width: 14px; flex: none; }
  .glyph { font-size: 12px; color: var(--fg-faint); }
  .name {
    font-size: 13px;
    font-weight: 500;
    color: var(--fg-primary);
    min-width: min(12ch, 100%);
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }
  :global(.tile-row.focused) .name { font-weight: 600; }
  .state-word { font-size: 11.5px; white-space: nowrap; color: var(--fg-muted); }
  .state-word[data-tone='needs'] { color: var(--state-needs); font-weight: 600; }
  .state-word[data-tone='fail'] { color: var(--state-fail); }
  .state-word[data-tone='off'] { color: var(--state-off); }

  .th-right {
    display: flex;
    align-items: center;
    gap: 10px;
    flex: 1 1 auto;
    min-width: 0;
    justify-content: flex-end;
    font-size: 12px;
  }
  .project { display: inline-flex; gap: 6px; white-space: nowrap; flex: 0 1 auto; min-width: 0; overflow: hidden; }
  .project-name { color: var(--fg-secondary); }
  .branch { color: var(--fg-muted); }
  .machine { font-size: 11px; color: var(--fg-muted); white-space: nowrap; flex: none; }
  .machine.chip {
    color: var(--fg-secondary);
    border: 1px solid var(--border-strong);
    border-radius: 3px;
    padding: 0 4px;
  }

  .th-controls { display: flex; align-items: center; gap: 4px; flex: none; }
  .hover-row { display: inline-flex; align-items: center; gap: 2px; }
  /* The icon controls rest at 60 % (3:1 for non-text controls); identity text never dims. */
  .th-controls :global(.header-icon) { opacity: 0.6; }
  .th-controls :global(.header-icon:hover),
  .th-controls :global(.header-icon:focus-visible) { opacity: 1; }
  /* Touch: the controls are always drawn, at full opacity, in bigger hit areas 12 px apart. */
  :global([data-input-mode='touch']) .hover-row { opacity: 1; }
  :global([data-input-mode='touch']) .th-controls { gap: 12px; }
  :global([data-input-mode='touch']) .th-controls :global(.header-icon) { opacity: 1; min-width: 36px; min-height: 28px; }

  .visually-hidden {
    position: absolute; width: 1px; height: 1px; padding: 0; margin: -1px; overflow: hidden;
    clip: rect(0, 0, 0, 0); white-space: nowrap; border: 0;
  }

  /* Narrow: two lines — who and the controls first, the whole right group under them (46 px). */
  @container (max-width: 439px) {
    .th-left { order: 1; flex: 1 1 auto; }
    .th-controls { order: 2; }
    .th-right { order: 3; flex-basis: 100%; justify-content: flex-start; min-height: 18px; }
  }
</style>
