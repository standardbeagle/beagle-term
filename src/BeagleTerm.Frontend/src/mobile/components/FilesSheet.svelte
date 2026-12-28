<script lang="ts">
  /**
   * A terminal's files on the phone (DESIGN.md "Files"): browse them (`FileBrowser.svelte`), attach a file (it goes to the terminal's computer and its path
   * is typed at the prompt), send one without typing, or save a file from the computer to the phone by its path — as
   * the terminal printed it; the computer works out which file that is. Needs the Transfer files scope; without it the
   * sheet says how to turn it on.
   */
  import BottomSheet from './BottomSheet.svelte';
  import HeldNotice from './HeldNotice.svelte';
  import type { FileTransferStore } from '../file-transfer.svelte';

  interface Props {
    files: FileTransferStore;
    /** Whether the phone may type here (an agent, or a shell with Full terminal): attach types the path, else it only sends. */
    canType: boolean;
    /** A path to offer for saving (a path tapped in the terminal), if any. */
    initialPath?: string;
    /** What the terminal last refused: the terminal view's own line, which this sheet covers. */
    refused?: { text: string; words?: string; accept?: () => void } | null;
    /** Something is on its way to the terminal: nothing else is typed meanwhile. */
    typing?: boolean;
    onclose: () => void;
    /** Opens the file browser on the terminal's computer (view and edit its files). */
    onbrowse?: () => void;
  }

  let { files, canType, initialPath = '', refused = null, typing = false, onclose, onbrowse }: Props = $props();

  // svelte-ignore state_referenced_locally
  let path = $state(initialPath);
  let picker = $state<HTMLInputElement | null>(null);
  const busy = $derived(files.status?.kind === 'busy');

  async function picked(e: Event) {
    const input = e.currentTarget as HTMLInputElement;
    const chosen = Array.from(input.files ?? []);
    input.value = '';
    if (!chosen.length) return;
    if (canType) {
      if (await files.attach(chosen)) onclose();
    } else {
      await files.upload(chosen);
    }
  }
</script>

<BottomSheet title="Files" {onclose} testid="mobile-files-sheet" padded>
  {#if !files.allowed}
    <p class="muted" data-testid="mobile-files-off">
      This phone may not transfer files. Turn on “Transfer files” for it in BeagleTerm › Settings › Remote access on your
      computer.
    </p>
  {:else}
    {#if onbrowse}
      <section class="part">
        <button type="button" class="primary" onclick={onbrowse} data-testid="mobile-files-browse">Browse files</button>
        <p class="hint">See the files where this terminal is working, open one, and make a small edit.</p>
      </section>
    {/if}
    <section class="part">
      <input bind:this={picker} type="file" multiple class="hidden" onchange={picked} data-testid="mobile-files-input" />
      <button type="button" class="primary" disabled={busy} onclick={() => picker?.click()} data-testid="mobile-files-attach">
        {canType ? 'Attach a file' : 'Send a file to the computer'}
      </button>
      <p class="hint">
        {canType
          ? 'It goes to the computer this terminal runs on, and its path is typed at the prompt.'
          : 'It goes to the computer this terminal runs on. This phone cannot type here, so the path is shown below.'}
      </p>
    </section>

    <form class="part" onsubmit={(e) => { e.preventDefault(); void files.download(path); }}>
      <label class="label" for="mobile-files-path">Save a file from the computer</label>
      <div class="row">
        <input id="mobile-files-path" type="text" bind:value={path} placeholder="Path, e.g. ./out/report.pdf" autocapitalize="off"
          autocomplete="off" spellcheck="false" data-testid="mobile-files-path" />
        <button type="submit" disabled={busy || !path.trim()} data-testid="mobile-files-download">Save</button>
      </div>
    </form>
  {/if}

  {#if files.status}
    <div class="status" data-kind={files.status.kind} role="status" data-testid="mobile-files-status">
      <span>{files.status.text}</span>
      {#if files.status.cancel}
        <button type="button" onclick={files.status.cancel} data-testid="mobile-files-cancel">Cancel</button>
      {/if}
      {#if files.status.retry}
        <button type="button" onclick={files.status.retry} data-testid="mobile-files-retry">Retry</button>
      {/if}
      {#if files.status.typePaths && canType}
        <button type="button" disabled={typing} onclick={files.status.typePaths} data-testid="mobile-files-type">Type {(files.status.paths?.length ?? 0) > 1 ? 'their paths' : 'its path'}</button>
      {/if}
      {#each files.status.paths ?? [] as p (p)}
        <code class="path" data-testid="mobile-files-path-result">{p}</code>
      {/each}
    </div>
  {/if}
  {#if refused}
    <div class="held" role="status" data-testid="mobile-files-held"><HeldNotice text={refused.text} words={refused.words} busy={typing} onaccept={refused.accept} /></div>
  {/if}
</BottomSheet>

<style>
  .part {
    display: flex;
    flex-direction: column;
    gap: 6px;
    margin-bottom: 14px;
  }
  .hidden {
    display: none;
  }
  .primary,
  .row button {
    min-height: 44px;
    padding: 0 14px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--accent);
    color: var(--text-on-accent, #fff);
    font: inherit;
    font-weight: 600;
  }
  .row {
    display: flex;
    gap: 6px;
  }
  .row input {
    flex: 1;
    min-height: 44px;
    min-width: 0;
    padding: 0 10px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
  }
  .label {
    font-weight: 600;
  }
  .hint,
  .muted {
    color: var(--text-muted);
    font-size: 13px;
  }
  .held {
    display: flex;
    align-items: center;
    gap: 8px;
    margin-top: 8px;
    padding: 4px 4px 4px 10px;
    border-radius: 10px;
    background: var(--intent-warning-bg);
    font-size: 14px;
  }
  .status {
    display: flex;
    flex-direction: column;
    gap: 4px;
    padding: 8px 10px;
    border-radius: 10px;
    background: var(--surface-raised);
    font-size: 14px;
  }
  .status[data-kind='error'] {
    color: var(--intent-error);
  }
  .path {
    word-break: break-all;
    font-size: 12px;
  }
</style>
