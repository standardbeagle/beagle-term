<script lang="ts">
  /**
   * What an empty desktop shows above its command bar (docs/features/start-page.md): that the terminal is ready,
   * or that there is none to start in yet, and what the session server found on this computer to start with. It never takes the focus by itself: Tab in an empty command
   * bar comes here (`enter`), Esc goes back, and Tab goes on.
   */
  import { onDestroy } from 'svelte';
  import { startLook } from '$lib/stores/start-look.svelte';
  import { detailOf, markOf, noteFor, type StartEntry, type StartNote } from '$lib/utils/start-found';

  interface Props {
    /** The desktop has no terminal: the page then says to start one. */
    noTerminal?: boolean;
    onTake: (entry: StartEntry) => void;
    /** Back to the command bar. */
    onLeave: () => void;
  }
  let { noTerminal = false, onTake, onLeave }: Props = $props();

  const look = startLook();
  onDestroy(() => look.stop());

  const entries = $derived(look.found?.entries ?? []);
  const notes = $derived((look.found?.sources ?? []).map(noteFor).filter((n): n is StartNote => n !== null));

  let page = $state<HTMLElement>();
  /** The row Tab comes to; the last one that had the focus. */
  let current = $state<string | null>(null);
  const reachable = $derived(entries.some((e) => e.id === current) ? current : entries[0]?.id ?? null);

  const stops = (): HTMLElement[] => [...(page?.querySelectorAll<HTMLElement>('button') ?? [])];

  /** Moves the keyboard into the page. False when there is nothing here to press. */
  export function enter(): boolean {
    const to = page?.querySelector<HTMLElement>('.start-entry[tabindex="0"]') ?? stops()[0];
    to?.focus();
    return !!to;
  }

  function onKeydown(event: KeyboardEvent) {
    if (event.ctrlKey || event.altKey || event.metaKey) return;
    const all = stops();
    const at = all.indexOf(document.activeElement as HTMLElement);
    const digit = /^[1-9]$/.test(event.key) ? Number(event.key) : 0;
    let to: HTMLElement | undefined;
    if (event.key === 'ArrowDown') to = all[Math.min(all.length - 1, at + 1)];
    else if (event.key === 'ArrowUp') to = all[Math.max(0, at - 1)];
    else if (event.key === 'Home') to = all[0];
    else if (event.key === 'End') to = all[all.length - 1];
    else if (digit) to = page?.querySelectorAll<HTMLElement>('.start-entry')[digit - 1];
    else if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      onLeave();
      return;
    } else {
      // Enter and Space press the row; nothing behind the page reads them as its own.
      if (event.key === 'Enter' || event.key === ' ') event.stopPropagation();
      return;
    }
    event.preventDefault();
    event.stopPropagation();
    to?.focus();
  }

  /** One source, or all of it after an error. The button goes with the line it was in, so the keyboard goes back. */
  function retry(source?: string) {
    if (source) look.retry(source);
    else look.restart();
    onLeave();
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<section class="start-page" data-testid="start-page" aria-labelledby="start-title" bind:this={page} onkeydown={onKeydown}>
  <h2 id="start-title">{noTerminal ? 'Start a terminal' : 'Your terminal is ready'}</h2>
  <p class="lead">Type a command, or start with something found on this computer.</p>
  {#if entries.length > 0}
    <h3>Found on this computer</h3>
    <ul>
      {#each entries as entry (entry.id)}
        <li>
          <button type="button" class="start-entry" data-source={entry.source} tabindex={entry.id === reachable ? 0 : -1}
            onfocus={() => (current = entry.id)} onclick={() => onTake(entry)}>
            <span class="mark" aria-hidden="true">{markOf(entry)}</span>
            <span class="name">{entry.name}</span>
            <span class="detail">{detailOf(entry)}</span>
          </button>
        </li>
      {/each}
    </ul>
  {/if}
  <div class="notes" role="status">
    {#each notes as note (note.source)}
      <p data-testid="start-note" data-source={note.source}>{note.text}
        {#if note.retry}<button type="button" class="again" onclick={() => retry(note.source)}>Retry</button>{/if}</p>
    {/each}
    {#if look.error}
      <p data-testid="start-error">{look.error} <button type="button" class="again" onclick={() => retry()}>Retry</button></p>
    {/if}
  </div>
</section>

<style>
  .start-page {
    box-sizing: border-box;
    width: 100%;
    max-width: 560px;
    margin: 0 auto;
    padding: clamp(12px, 6vh, 64px) 0 16px;
    font-family: var(--font-ui, inherit);
    overflow-wrap: anywhere;
    color: var(--text-primary);
  }
  h2 { margin: 0 0 4px; font-size: calc(20 * var(--px)); font-weight: 600; }
  .lead { margin: 0 0 20px; font-size: calc(14 * var(--px)); color: var(--text-muted); }
  h3 { margin: 0 0 6px; font-size: calc(12 * var(--px)); font-weight: 600; color: var(--text-muted); }
  ul { list-style: none; margin: 0; padding: 0; border: 1px solid var(--border-color); border-radius: 8px; overflow: hidden; }
  li + li { border-top: 1px solid var(--border-color); }
  .start-entry {
    display: flex;
    align-items: center;
    gap: 12px;
    width: 100%;
    min-height: 36px;
    padding: 6px 12px;
    background: var(--bg-secondary);
    border: 0;
    color: inherit;
    font: inherit;
    font-size: calc(14 * var(--px));
    text-align: left;
    cursor: pointer;
  }
  .start-entry:hover { background: var(--bg-tertiary); }
  .start-entry:focus-visible { outline: 2px solid var(--border-focus); outline-offset: -2px; background: var(--bg-tertiary); }
  .mark { flex: none; width: 32px; font-size: calc(11 * var(--px)); font-weight: 700; color: var(--text-muted); }
  .name { flex: 0 1 auto; min-width: 0; font-weight: 600; }
  .detail { flex: 1 1 0; min-width: 0; color: var(--text-muted); font-size: calc(13 * var(--px)); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .notes { margin-top: 12px; font-size: calc(13 * var(--px)); color: var(--text-muted); }
  .notes p { margin: 0 0 6px; }
  .again { padding: 2px 8px; background: none; border: 1px solid var(--border-color); border-radius: 4px; color: var(--text-primary); font: inherit; cursor: pointer; }
  .again:hover { background: var(--bg-tertiary); }
  .again:focus-visible { outline: 2px solid var(--border-focus); }
  /* A finger's rows. */
  @media (pointer: coarse), (max-width: 900px) {
    .start-entry { min-height: 44px; }
    .again { min-height: 44px; padding: 2px 16px; }
  }
</style>
