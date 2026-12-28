<script lang="ts">
  /**
   * What the user typed into a program that ended without reading it, on one line of that program's own block
   * (unread-typing.svelte.ts). Shown only when the text could not go straight into the command box: the box holds
   * something, or the pane has none. Typing that may have been hidden input is told of, and nothing about it shown.
   */
  import { unreadTyping } from '$lib/stores/unread-typing.svelte';
  import { copyText } from '$lib/utils/terminal-copy';

  /** Characters of it on the page. It may be a long paste. */
  const SHOWN = 1_000;

  interface Props { executionId: string }
  let { executionId }: Props = $props();

  const line = $derived(unreadTyping.lineOf(executionId));
  /** One line on screen, however many were typed; the buttons take the text as it was. */
  const begins = $derived(line && line.text.length > SHOWN ? `${line.text.slice(0, SHOWN)}…` : (line?.text ?? ''));
  const shown = $derived(begins.replace(/\n/g, ' ⏎ '));
  let copied = $state<'yes' | 'no' | null>(null);

  async function copy(): Promise<void> {
    if (!line?.text) return;
    copied = (await copyText(line.text)) ? 'yes' : 'no';
  }
</script>

{#if line}
  <div class="unread-typing" data-testid="unread-typing" data-withheld={line.withheld || undefined}>
    <span class="label" role="status" aria-live="polite" title={begins || undefined}>
      {#if line.text}Not read by {line.program}: <span class="typed" data-testid="unread-typing-text">{shown}</span>{/if}
      {#if line.withheld}<span class="hidden-part" data-testid="unread-typing-withheld">Some typing was not read</span>{/if}
    </span>
    <span class="acts">
      {#if line.text}
        {#if unreadTyping.canPut(line)}
          <button type="button" class="act" data-testid="unread-typing-put" onclick={() => unreadTyping.put(executionId)}
            title="Add it to the command box. Nothing is run.">Put in command box</button>
        {/if}
        <button type="button" class="act" data-testid="unread-typing-copy" onclick={copy}
          >{copied === 'yes' ? 'Copied' : copied === 'no' ? 'Copy failed' : 'Copy'}</button>
      {/if}
      <button type="button" class="act close" data-testid="unread-typing-close" data-panel-close aria-label="Close" title="Close"
        onclick={() => unreadTyping.close(executionId)}>×</button>
    </span>
  </div>
{/if}

<style>
  .unread-typing {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 2px 8px;
    min-height: calc(22 * var(--px));
    padding: 0 8px;
    font-size: calc(11 * var(--px));
    color: var(--fg-muted);
  }

  .label {
    flex: 1 1 calc(160 * var(--px));
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .typed { font-family: var(--font-mono, monospace); color: var(--fg-primary); }
  .typed + .hidden-part { margin-left: 8px; }

  .acts { display: flex; flex: none; gap: 8px; margin-left: auto; }

  .act {
    padding: 0 8px;
    min-height: max(calc(18 * var(--px)), var(--tap));
    font-size: calc(11 * var(--px));
    color: var(--fg-primary);
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    cursor: pointer;
  }

  .close { padding: 0 6px; border-color: transparent; }
  .act:hover { border-color: var(--accent); }
  .act:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
