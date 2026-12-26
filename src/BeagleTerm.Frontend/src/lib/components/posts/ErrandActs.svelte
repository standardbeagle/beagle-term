<script lang="ts">
  /**
   * The buttons of something only the user can do elsewhere (`PostErrand`): straight to the place, named by its address and not by the
   * poster's words, and "It's done" where the place does not say so itself. The same in the bar, the panel and the phone's list.
   */
  import type { PostErrand } from '$lib/stores/post-model';

  interface Props {
    errand: PostErrand;
    /** Opens the place; resolves to why it could not, or null. */
    open: (url: string) => Promise<string | null>;
    done: () => Promise<string | null>;
    onerror?: (message: string | null) => void;
    disabled?: boolean;
    touch?: boolean;
    /** Only one of the two: the bar's narrow line keeps the way there and folds the rest. */
    only?: 'open' | 'done';
  }

  let { errand, open, done, onerror = () => {}, disabled = false, touch = false, only }: Props = $props();

  const place = $derived.by(() => {
    try {
      return new URL(errand.url).host;
    } catch {
      return 'the page';
    }
  });
</script>

{#if only !== 'done'}
  <button type="button" class="primary" class:touch {disabled} title={errand.url} data-testid="errand-open"
    onclick={() => void open(errand.url).then(onerror)}>Open {place}</button>
{/if}
{#if only !== 'open' && errand.state === 'waiting' && !errand.watched}
  <button type="button" class:touch {disabled} title="Take it down: you did it" data-testid="errand-done"
    onclick={() => void done().then(onerror)}>It's done</button>
{/if}

<style>
  button {
    max-width: 100%;
    padding: 2px 10px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    cursor: pointer;
  }
  .primary {
    border-color: transparent;
    background: var(--accent);
    /* The whole host, never cut: the end of it says whose it is. */
    white-space: normal;
    overflow-wrap: anywhere;
    color: var(--on-accent);
  }
  .touch {
    min-height: 44px;
    padding: 4px 14px;
    border-radius: 10px;
    touch-action: manipulation;
  }
  button:disabled {
    opacity: 0.55;
    cursor: default;
  }
  button:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
</style>
