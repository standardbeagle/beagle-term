<script lang="ts">
  /**
   * One header row per tile (core-state UI, Decision 2): the state orb, then the title — a user template
   * (`formatTileTitle`, Settings → Appearance → Tile titles) whose primary piece is the strongest text and is kept
   * longest when the row runs out of room, the rest secondary — then a state word for the states that ask for a look
   * (unless the template places `{state}` itself), the mail mark, and the controls, which recede: the hover row (Stop,
   * Fullscreen, splits, Dock) fades in on hover or keyboard focus, `⋯` and `✕` rest at 60 %. Identity text is always
   * at full opacity. The machine piece keeps its rule (muted on the desktop's own machine, a chip elsewhere) and is
   * never the first thing to go. The piece that carries the place (the directory, else the project or folder) opens
   * the place card.
   *
   * The host row is the drag handle, the focus target and the group.
   */
  import type { Snippet } from 'svelte';
  import StateOrb from './rail/StateOrb.svelte';
  import PlaceCwd from './PlaceCwd.svelte';
  import type { PlaceView } from '$lib/stores/process-identity';
  import type { MachineLabel, TileState } from '$lib/utils/tile-header';
  import type { TileTitle, TileTitlePiece } from '$lib/utils/tile-title';

  interface Props {
    /** The formatted title (`formatTileTitle`). */
    title: TileTitle;
    /** The title's tooltip: the name and the full command line, and the program's own title when it says more. */
    nameTitle?: string;
    headerState: TileState;
    /** The view's kind glyph in place of the orb (a folder, a file, a page): no state. */
    glyph?: string;
    place?: PlaceView | null;
    /** The machine, for the place card's machine line. */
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
    title, nameTitle, headerState, glyph, place = null, machine = null,
    desktopId = null, ownerProcessId = null, cwdTestId = 'pty-cwd', badges, mail, status, hover, trailing
  }: Props = $props();

  let cwdSlot: { showCard(): void } | undefined = $state();
  /** `⋯ → Location…`: the place card, from the menu. */
  export function showPlaceCard() {
    cwdSlot?.showCard();
  }

  const TEST_IDS: Partial<Record<TileTitlePiece['key'], string>> = {
    name: 'pane-name', project: 'pane-project', branch: 'pane-branch', dir: 'pane-dir', process: 'pane-process', host: 'pty-host'
  };
  const testIdOf = (p: TileTitlePiece) => (p.key === 'cwd' ? cwdTestId : TEST_IDS[p.key]);
  /**
   * Which piece carries the place card: the title's place piece (the directory, else the project or folder), else —
   * when the template shows none of them — the primary piece, so the card is still one click from the title.
   */
  const ANCHORABLE: ReadonlySet<string> = new Set(['cwd', 'project', 'dir', 'name', 'process', 'branch']);
  const anchorAt = $derived.by(() => {
    if (!place) return -1;
    const at = title.pieces.findIndex((p) => p.key === title.placeKey);
    if (at >= 0) return at;
    return title.pieces.findIndex((p) => p.primary && ANCHORABLE.has(p.key));
  });
</script>

<!-- The host draws the row itself (`.tile-row`, global.css): its focus, drag and keyboard handling are its own. -->
<div class="th-left">
  <span class="orb-slot" title={headerState.word ?? headerState.label} aria-hidden="true">
    {#if glyph}<span class="glyph">{glyph}</span>{:else}<StateOrb state={headerState.orb} flow={headerState.orb === 'working'} size={14} />{/if}
  </span>
  <span class="th-title" data-testid="tile-title" title={nameTitle}>
    {#each title.pieces as piece, i (i)}
      {#if piece.key === 'literal'}
        <span class="sep" aria-hidden="true">{piece.text}</span>
      {:else if place && i === anchorAt}
        <span class="piece place" class:primary={piece.primary} data-piece={piece.key} data-primary={piece.primary ? '' : undefined}>
          <PlaceCwd bind:this={cwdSlot} {place} {desktopId} {ownerProcessId} hostLine={machine?.title ?? null}
            testId={testIdOf(piece)} label={piece.key === 'cwd' ? undefined : piece.key === 'branch' ? `⎇ ${piece.text}` : piece.text} />
        </span>
      {:else if piece.key === 'host'}
        <span class="piece machine" class:chip={piece.chip} class:primary={piece.primary} data-piece="host"
          data-primary={piece.primary ? '' : undefined} data-testid="pty-host" title={piece.title}>{piece.text}</span>
      {:else if piece.key === 'state'}
        <span class="piece state-word" class:primary={piece.primary} data-piece="state" data-tone={piece.tone}
          data-testid="tile-state-word">{piece.text}</span>
      {:else}
        <span class="piece" class:primary={piece.primary} class:faint={piece.faint} class:fallback={piece.fallback}
          data-piece={piece.key} data-primary={piece.primary ? '' : undefined} data-testid={testIdOf(piece)}
          title={piece.title}>{#if piece.key === 'branch'}<span aria-hidden="true">{'⎇ '}</span>{/if}{piece.text}</span>
      {/if}
    {/each}
  </span>
  {#if headerState.word && !title.shows.has('state')}
    <span class="state-word" data-tone={headerState.tone} data-testid="tile-state-word">{headerState.word}</span>
  {:else if !glyph && !headerState.word}
    <span class="visually-hidden">{headerState.label}</span>
  {/if}
  {@render badges?.()}
  {@render mail?.()}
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
    flex: 1 1 auto;
  }
  .orb-slot { display: inline-flex; align-items: center; justify-content: center; width: 14px; flex: none; }
  .glyph { font-size: 12px; color: var(--fg-faint); }

  /* The title: pieces and separators on one line. The primary piece shrinks last (it keeps the most room), the
     machine never shrinks, every other piece gives way first. */
  .th-title {
    display: flex;
    align-items: baseline;
    min-width: 0;
    flex: 0 1 auto;
    overflow: hidden;
    white-space: nowrap;
    font-size: 12px;
    color: var(--fg-muted);
  }
  .piece { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex: 0 4 auto; }
  .piece.primary {
    font-size: 13px;
    font-weight: 500;
    color: var(--fg-primary);
    flex: 0 1 auto;
    min-width: min(12ch, 100%);
  }
  :global(.tile-row.focused) .piece.primary { font-weight: 600; }
  .piece[data-piece='project']:not(.primary) { color: var(--fg-secondary); }
  .piece.fallback:not(.primary) { color: var(--fg-muted); }
  .piece.faint { color: var(--fg-faint, var(--text-subtle)); }
  .sep { white-space: pre; flex: none; color: var(--fg-faint, var(--fg-muted)); }
  .piece.place { display: inline-flex; }
  .piece.place :global(.place-slot) { flex: 0 1 auto; min-width: 0; }
  .piece.place.primary :global(.place-cwd) { color: var(--fg-primary); }

  .state-word { font-size: 11.5px; white-space: nowrap; color: var(--fg-muted); flex: none; }
  .state-word[data-tone='needs'] { color: var(--state-needs); font-weight: 600; }
  .state-word[data-tone='fail'] { color: var(--state-fail); }
  .state-word[data-tone='off'] { color: var(--state-off); }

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

</style>
