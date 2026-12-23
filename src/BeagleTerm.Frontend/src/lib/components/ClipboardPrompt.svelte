<script lang="ts">
  import { onMount, untrack } from 'svelte';
  import { keepClear } from '$lib/actions/clear-of-entry';
  import { clipboardPrompt } from '$lib/stores/clipboard-prompt.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { isOnScreen } from '$lib/utils/question-placement';

  const req = $derived(clipboardPrompt.current);
  /** Asked of a terminal the user can see: a card on it, no scrim, nothing takes the keyboard (question-placement.ts). */
  const inPlace = $derived(req?.placement === 'in-place');
  let denyButton: HTMLButtonElement | undefined = $state();
  let cardEl: HTMLDivElement | undefined = $state();
  /** Where the in-place card sits: the bottom edge of the asking terminal, while it is on screen. */
  let anchor = $state<{ left: number; top: number; width: number } | null>(null);

  onMount(() => {
    function onKey(event: KeyboardEvent) {
      // Only while a question is on screen. This component is always mounted and listens in the
      // capture phase, so an unconditional handler swallowed EVERY Escape in the app — no dialog,
      // picker or overlay could be closed from the keyboard. An in-place card answers Escape only
      // from inside it: the terminal beside it is where the user types, and Escape is theirs there.
      const q = clipboardPrompt.current;
      if (event.key !== 'Escape' || !q) return;
      if (q.placement === 'in-place' && !(cardEl && event.target instanceof Node && cardEl.contains(event.target))) return;
      event.preventDefault();
      event.stopPropagation();
      clipboardPrompt.answer(false);
    }
    window.addEventListener('keydown', onKey, { capture: true });
    // Closed without an answer (the app is going away) counts as a refusal.
    return () => {
      window.removeEventListener('keydown', onKey, { capture: true });
      clipboardPrompt.answer(false);
    };
  });

  // Deny holds focus, so a stray Enter or space refuses rather than grants — and only when the
  // user is not typing (center-focus claimDialog). In place, nothing takes focus at all: the
  // terminal's ring says it is asking, and the user comes to the card.
  $effect(() => {
    if (!req || inPlace || !denyButton) return;
    const asked = denyButton;
    untrack(() => centerFocus.claimDialog(asked));
    return () => centerFocus.releaseDialog(asked);
  });

  // The card follows its terminal (a pane resizes, a block scrolls) and hides while the terminal is
  // off screen (another desktop): the question waits, its tab and ring still say so.
  $effect(() => {
    const el = inPlace ? req?.askerEl : null;
    if (!el) {
      anchor = null;
      return;
    }
    let frame = 0;
    const place = () => {
      if (isOnScreen(el)) {
        const r = el.getBoundingClientRect();
        const next = { left: Math.round(r.left), top: Math.round(r.bottom), width: Math.round(r.width) };
        if (!anchor || anchor.left !== next.left || anchor.top !== next.top || anchor.width !== next.width) anchor = next;
      } else if (anchor) {
        anchor = null;
      }
      frame = requestAnimationFrame(place);
    };
    // Untracked: `place` reads the anchor it writes.
    untrack(place);
    return () => cancelAnimationFrame(frame);
  });
</script>

{#snippet body(q: NonNullable<typeof req>)}
  <h3 id="cp-title">
    {q.kind === 'read' ? 'A program wants to read your clipboard' : 'A program wants to set your clipboard'}
  </h3>
  <p id="cp-desc">
    {#if q.kind === 'read'}
      It may be on a remote machine. Anything you have copied, including passwords, would be
      sent to it.
    {:else}
      It asked to replace what you have copied with this:
    {/if}
  </p>
  {#if q.kind === 'write'}
    <pre class="preview">{q.preview}{q.truncated ? '…' : ''}</pre>
  {/if}
  <div class="actions">
    <button type="button" bind:this={denyButton} onclick={() => clipboardPrompt.answer(false)}>Deny</button>
    <button type="button" class="allow" onclick={() => clipboardPrompt.answer(true)}>Allow once</button>
  </div>
{/snippet}

{#if req && inPlace}
  {#if anchor}
    <div class="dialog in-place" bind:this={cardEl} use:keepClear role="group" aria-labelledby="cp-title" aria-describedby="cp-desc"
      data-testid="clipboard-question" data-placement="in-place"
      style:left="{anchor.left}px" style:top="{anchor.top}px" style:width="{anchor.width}px">
      {@render body(req)}
    </div>
  {/if}
{:else if req}
  <div class="scrim">
    <div class="dialog" use:keepClear role="alertdialog" aria-modal="true" aria-labelledby="cp-title" aria-describedby="cp-desc"
      data-testid="clipboard-question" data-placement="dialog">
      {@render body(req)}
      <p class="hint">Change the default in Settings &rsaquo; Privacy.</p>
    </div>
  </div>
{/if}

<style>
  .scrim {
    position: fixed;
    inset: 0;
    z-index: 1100;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }
  .dialog {
    width: min(480px, 92vw);
    padding: 20px;
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    box-shadow: 0 8px 32px var(--scrim-overlay);
    color: var(--text-primary);
  }
  /* In place: hung from the bottom edge of the asking terminal, inside it, over nothing else. */
  .dialog.in-place {
    position: fixed;
    z-index: 900;
    box-sizing: border-box;
    max-width: 100vw;
    padding: 10px 14px;
    transform: translateY(-100%);
    border-color: var(--accent-orange);
    box-shadow: 0 -2px 12px var(--scrim-overlay);
  }
  .dialog.in-place h3 { font-size: 0.95em; margin-bottom: 4px; }
  .dialog.in-place p { margin-bottom: 8px; }
  h3 { margin: 0 0 8px; font-size: 1.05em; }
  p { margin: 0 0 12px; color: var(--text-muted, var(--text-primary)); font-size: 0.9em; }
  .hint { margin: 12px 0 0; color: var(--text-subtle); font-size: 0.8em; }
  .preview {
    max-height: 180px;
    overflow: auto;
    margin: 0 0 12px;
    padding: 8px;
    white-space: pre-wrap;
    word-break: break-all;
    background-color: var(--surface-base);
    border: 1px solid var(--border);
    border-radius: 4px;
    font-family: var(--font-mono, monospace);
    font-size: 0.85em;
  }
  .actions { display: flex; flex-wrap: wrap; justify-content: flex-end; gap: 8px; }
  button {
    padding: 6px 14px;
    background: transparent;
    border: 1px solid var(--border);
    border-radius: 5px;
    color: var(--text-primary);
    cursor: pointer;
  }
  button:hover { background-color: var(--bg-hover); }
  button.allow { background-color: var(--accent); border-color: var(--accent); color: var(--text-on-accent); }
</style>
