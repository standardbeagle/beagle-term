<script lang="ts">
  /**
   * A file path tapped on a terminal's screen (`WatchScreen.svelte`): the path as the terminal printed it, with its
   * line, and what the phone can do with it. The desktop opens a path in its viewer on the terminal's host; the
   * phone has no viewer of a host's files, so it offers the path itself — copied, or put into the compose box for
   * the agent — and Download, which hands it to the Files sheet (`FilesSheet.svelte`): the host resolves the path as
   * the terminal printed it, the same rule as a desktop click, and the Files sheet says what the `files` scope allows.
   */
  import BottomSheet from './BottomSheet.svelte';
  import { pathLabel, type ScreenLink } from '../screen-layout';

  interface Props {
    link: Extract<ScreenLink, { kind: 'path' }>;
    /** Put the path into the compose box; absent when this phone cannot type into the terminal. */
    oninsert?: (text: string) => void;
    /** Save the file to this phone (the path without its line); absent where the view offers no Files sheet. */
    ondownload?: (path: string) => void;
    onclose: () => void;
  }

  let { link, oninsert, ondownload, onclose }: Props = $props();

  const label = $derived(pathLabel(link));
  let copied = $state<'yes' | 'no' | null>(null);

  async function copy() {
    try {
      await navigator.clipboard.writeText(label);
      copied = 'yes';
    } catch {
      copied = 'no';
    }
  }
</script>

<BottomSheet title="File path" {onclose} testid="path-sheet" compact>
  <p class="path" data-testid="path-sheet-path">{label}</p>
  <div class="actions">
    <button type="button" class="action" onclick={() => void copy()} data-testid="path-sheet-copy">Copy path</button>
    {#if ondownload}
      <button type="button" class="action" onclick={() => ondownload?.(link.path)} data-testid="path-sheet-download">Download</button>
    {/if}
    {#if oninsert}
      <button type="button" class="action" onclick={() => { oninsert?.(label); onclose(); }} data-testid="path-sheet-insert">Add to message</button>
    {/if}
  </div>
  {#if copied}
    <p class="note" role="status" data-testid="path-sheet-status">
      {copied === 'yes' ? 'Copied.' : 'This browser would not copy it. Press and hold the path to select it.'}
    </p>
  {/if}
</BottomSheet>

<style>
  .path {
    font-family: var(--font-mono, ui-monospace, 'SF Mono', Menlo, Consolas, monospace);
    font-size: 14px;
    overflow-wrap: anywhere;
    user-select: text;
    margin: 0 0 12px;
  }

  .actions {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }

  .action {
    min-height: 44px;
    padding: 0 16px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
  }

  .note {
    margin: 10px 0 0;
    font-size: 13px;
    color: var(--text-muted);
  }
</style>
