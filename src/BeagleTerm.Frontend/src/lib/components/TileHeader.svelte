<script lang="ts">
  /**
   * One header row per tile (core-state UI, Decision 2): the state orb, then the title — a user template
   * (`formatTileTitle`, Settings → Appearance → Tile titles) whose primary piece is the strongest text and is kept
   * longest when the row runs out of room, the rest secondary — then a state word for the states that ask for a look
   * (unless the template places `{state}` itself), the mail mark, and the controls, which recede: the hover row (Stop,
   * Fullscreen, splits, Dock) fades in on hover or keyboard focus, `⋯` and `✕` rest at 60 %. Identity text is always
   * at full opacity. The primary piece — the project, in the default terminal title — is the one strong word on the
   * row, and it keeps its room: the pieces after it (the branch, the machine) drop whole, from the end, before a
   * letter of it is cut (`tileTitleSegments`). The machine keeps its look (muted on the desktop's own machine, a chip
   * elsewhere). The piece that carries the place (the directory, else the project or folder) opens the place card.
   *
   * The host row is the drag handle, the focus target and the group.
   */
  import type { Snippet } from 'svelte';
  import StateOrb from './rail/StateOrb.svelte';
  import type { ShellStatus } from '$lib/stores/console.svelte';
  import ConsoleIcon from './ConsoleIcon.svelte';
  import PlaceCwd from './PlaceCwd.svelte';
  import type { PlaceView } from '$lib/stores/process-identity';
  import type { MachineLabel, TileState } from '$lib/utils/tile-header';
  import { tileTitleSegments, type TileTitle, type TileTitlePiece, type TileTitleSegment } from '$lib/utils/tile-title';

  interface Props {
    /** The formatted title (`formatTileTitle`). */
    title: TileTitle;
    /** The title's tooltip: the name and the full command line, and the program's own title when it says more. */
    nameTitle?: string;
    headerState: TileState;
    /** The view's kind glyph in place of the orb (a folder, a file, a page): no state. */
    glyph?: string;
    /** The desktop's console: its own icon, the state a badge on it. */
    console?: { link: ShellStatus } | null;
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
    /** The header has no `⋯` that holds the hover row's acts, so a narrow one keeps its buttons (a console's pane). */
    keepButtons?: boolean;
    /**
     * Say where it runs after the title — "in ~/work/core/agnt" — when the title template shows no directory: a program
     * launched from the bar must never start somewhere the user cannot see (a failed `cd` before `claude`).
     */
    showWhere?: boolean;
    /**
     * Whether a working orb turns: the daemon's flow (`processRingFlow`) where the caller has it, else undefined —
     * a working orb turns, as it always did.
     */
    flow?: boolean;
  }

  let {
    title, nameTitle, headerState, glyph, console = null, place = null, machine = null,
    desktopId = null, ownerProcessId = null, cwdTestId = 'pty-cwd', badges, mail, status, hover, trailing, keepButtons = false, showWhere = false, flow
  }: Props = $props();

  let cwdSlot: { showCard(): void } | undefined = $state();
  /** `⋯ → Location…`: the place card, from the menu. */
  export function showPlaceCard() {
    cwdSlot?.showCard();
  }

  const TEST_IDS: Partial<Record<TileTitlePiece['key'], string>> = {
    name: 'pane-name', title: 'pane-title', agent: 'pane-agent', project: 'pane-project', branch: 'pane-branch', dir: 'pane-dir', process: 'pane-process', host: 'pty-host'
  };
  const testIdOf = (p: TileTitlePiece) => (p.key === 'cwd' ? cwdTestId : TEST_IDS[p.key]);
  /**
   * Which piece carries the place card: the title's place piece (the directory, else the project or folder), else —
   * when the template shows none of them — the primary piece, so the card is still one click from the title.
   */
  const ANCHORABLE: ReadonlySet<string> = new Set(['cwd', 'project', 'dir', 'name', 'process', 'branch']);
  /** The lead (up to the primary piece), which holds its room, and the rest, which drop whole from the end. */
  const segments = $derived(tileTitleSegments(title));
  const anchorAt = $derived.by(() => {
    if (!place) return -1;
    const at = title.pieces.findIndex((p) => p.key === title.placeKey);
    if (at >= 0) return at;
    return title.pieces.findIndex((p) => p.primary && ANCHORABLE.has(p.key));
  });
</script>

{#snippet segment(seg: TileTitleSegment)}
  {@const piece = seg.piece}
  {#if seg.before}<span class="sep" aria-hidden="true">{seg.before}</span>{/if}
  {#if place && seg.at === anchorAt}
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
  {#if seg.after}<span class="sep" aria-hidden="true">{seg.after}</span>{/if}
{/snippet}

<!-- The host draws the row itself (`.tile-row`, global.css): its focus, drag and keyboard handling are its own. -->
<div class="th-left">
  <span class="orb-slot" title={headerState.word ?? headerState.label} aria-hidden="true">
    {#if console}<ConsoleIcon state={headerState.orb} link={console.link} />{:else if glyph}<span class="glyph">{glyph}</span>{:else}<StateOrb state={headerState.orb} flow={headerState.orb === 'working' && (flow ?? true)} size={14} />{/if}
  </span>
  <span class="th-title" data-testid="tile-title" title={nameTitle}>
    <span class="th-lead">
      {#each segments.lead as seg (seg.at)}
        <span class="seg" class:primary={seg.piece.primary}>{@render segment(seg)}</span>
      {/each}
    </span>
    {#if segments.rest.length}
      <span class="th-rest">
        {#each segments.rest as seg (seg.at)}
          <span class="seg">{@render segment(seg)}</span>
        {/each}
      </span>
    {/if}
  </span>
  {#if showWhere && place?.cwd && !title.shows.has('cwd')}
    <span class="th-where" data-testid="pty-where-slot">
      <PlaceCwd {place} {desktopId} {ownerProcessId} hostLine={machine?.title ?? null} testId="pty-where" inWords />
    </span>
  {/if}
  {#if headerState.word && !title.shows.has('state')}
    <span class="state-word" data-tone={headerState.tone} data-testid="tile-state-word">{headerState.word}</span>
  {:else if !glyph && !headerState.word}
    <span class="visually-hidden">{headerState.label}</span>
  {/if}
  {@render badges?.()}
  {@render mail?.()}
</div>
<div class="th-controls" class:folds={!keepButtons}>
  {@render status?.()}
  {#if hover}<span class="hover-row pane-reveal">{@render hover()}</span>{/if}
  {@render trailing?.()}
</div>

<style>
  .th-left {
    display: flex;
    align-items: center;
    gap: 8px;
    /* Its room is what the controls leave, and the title shortens into it: a tile's header is one row at every width,
       since a second one is a line taken from the terminal. */
    min-width: 0;
    flex: 1 1 0;
    overflow: hidden;
  }
  /* Where it runs: muted, after the title, and the first thing to give up room (its path elides from the middle). */
  .th-where { display: inline-flex; flex: 0 1 auto; min-width: 6ch; overflow: hidden; }
  .th-where :global(.place-slot) { flex: 0 1 auto; min-width: 0; justify-content: flex-start; }
  .orb-slot { display: inline-flex; align-items: center; justify-content: center; width: 14px; flex: none; }
  .glyph { font-size: calc(12 * var(--px)); color: var(--fg-faint); }

  /* The title: one line, 16px tall. The lead (up to the primary piece) holds its room — only when it alone is wider
     than the row does its primary piece truncate, and pieces before a starred primary give way before it. The rest
     (after the primary) drop WHOLE from the end: they wrap onto a second line that is clipped away, so a narrow tile
     loses its machine, then its branch, and never shows half a chip or a dangling separator. */
  .th-title {
    display: flex;
    align-items: flex-start;
    /* The project's name is a button: for a finger the line is as tall as one. */
    --line: max(calc(18 * var(--px)), var(--tap));
    height: var(--line);
    min-width: 0;
    flex: 0 1 auto;
    overflow: hidden;
    white-space: nowrap;
    font-size: calc(12 * var(--px));
    line-height: calc(18 * var(--px));
    color: var(--fg-muted);
  }
  .th-lead { display: flex; align-items: flex-start; flex: none; max-width: 100%; min-width: 0; overflow: hidden; }
  .th-rest {
    display: flex;
    flex-wrap: wrap;
    align-items: flex-start;
    flex: 0 1 auto;
    min-width: 0;
    height: var(--line);
    /* Over the 18 px a pane's tab gives it (PaneTabs), which its text outgrows with the interface size. */
    min-height: var(--line);
    overflow: hidden;
  }
  /* A zero-width first item a line tall: the first segment can then wrap off too, instead of being clipped mid-word. */
  .th-rest::before { content: ''; width: 0; height: var(--line); }
  .seg { display: flex; align-items: center; height: var(--line); min-width: 0; white-space: nowrap; }
  .th-lead .seg { flex: 0 1 auto; overflow: hidden; }
  .th-lead .seg.primary { flex: none; max-width: 100%; }
  .th-rest .seg { flex: none; }
  .piece { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex: 0 1 auto; }
  /* The one strong word on the row: full contrast, a step up in size and weight; everything after it is quieter. */
  .piece.primary {
    font-size: calc(13 * var(--px));
    font-weight: 600;
    color: var(--fg-primary);
  }
  .piece[data-piece='project']:not(.primary) { color: var(--fg-secondary); }
  .piece.fallback:not(.primary) { color: var(--fg-muted); }
  .piece.faint { color: var(--fg-faint, var(--text-subtle)); }
  .sep { white-space: pre; flex: none; color: var(--fg-faint, var(--fg-muted)); }
  .piece.place { display: inline-flex; }
  .piece.place :global(.place-slot) { flex: 0 1 auto; min-width: 0; }
  .piece.place.primary :global(.place-cwd) { color: var(--fg-primary); }

  .state-word { font-size: calc(11.5 * var(--px)); white-space: nowrap; color: var(--fg-muted); flex: none; }
  .state-word[data-tone='needs'] { color: var(--state-needs); font-weight: 600; }
  .state-word[data-tone='fail'] { color: var(--state-fail); }
  .state-word[data-tone='off'] { color: var(--state-off); }

  .machine { font-size: calc(11 * var(--px)); color: var(--fg-muted); white-space: nowrap; flex: none; }
  .machine.chip {
    color: var(--fg-secondary);
    border: 1px solid var(--border-strong);
    border-radius: 3px;
    padding: 0 4px;
    line-height: calc(14 * var(--px)); /* + its border, inside the title's 18px line */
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

  /* A narrow tile (the row is the container, global.css): the name, ⋯ and ✕. What the other buttons do is in ⋯. */
  @container (max-width: 440px) {
    .folds .hover-row,
    .folds :global(.pane-reveal) { display: none; }
  }
  /* Finger-sized, they need more room before they leave the name any. */
  @container (max-width: 640px) {
    :global([data-input-mode='touch']) .folds .hover-row,
    :global([data-input-mode='touch']) .folds :global(.pane-reveal) { display: none; }
  }
  .visually-hidden {
    position: absolute; width: 1px; height: 1px; padding: 0; margin: -1px; overflow: hidden;
    clip: rect(0, 0, 0, 0); white-space: nowrap; border: 0;
  }

</style>
