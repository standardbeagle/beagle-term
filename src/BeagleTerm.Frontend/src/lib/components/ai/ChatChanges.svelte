<!--
  Every file the chat changed, each with all its edits as one change, against the file as it is on the agent's host now. It is
  read when it is opened. Only what the agent reported can be listed, and the list says so.
-->
<script lang="ts">
  import { onMount } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import { combinedChange, type ChangedFile, type ChatChanges, type CombinedChange } from '$lib/utils/chat-changes';
  import { showControls } from '$lib/utils/control-marks';
  import type { FileReadReply } from '$lib/utils/editor-file';
  import { count } from '$lib/utils/formats.svelte';
  import { changeBetween } from '$lib/utils/proposed-change';
  import ProposedChange from './ProposedChange.svelte';

  interface Props {
    read: (signal: AbortSignal) => Promise<ChatChanges>;
    /** The session whose host the files are on. */
    sessionManagerId?: string;
    /** The agent's name. */
    agent: string;
    onClose: () => void;
  }

  let { read, sessionManagerId, agent, onClose }: Props = $props();

  let changes = $state.raw<ChatChanges | null>(null);
  /** By path. Missing while the file is read. */
  let combined = $state.raw<Record<string, CombinedChange>>({});
  let failure = $state<string | null>(null);
  let dialog: HTMLDivElement;

  /** Files read at once. */
  const AT_ONCE = 4;

  async function combine(file: ChangedFile, signal: AbortSignal): Promise<void> {
    const outcome = await tryRequest<FileReadReply>('file:read', { path: file.path, sessionId: sessionManagerId }, { signal });
    if (signal.aborted) return;
    combined = { ...combined, [file.path]: together(file, outcome.ok ? outcome.value : outcome.error.message) };
  }

  function together(file: ChangedFile, now: FileReadReply | string): CombinedChange {
    const unread = typeof now === 'string' ? now
      : now.editable === false ? now.unsupportedReason || 'it is not text'
      : !now.isNew && typeof now.content !== 'string' ? 'its host gave no content' : null;
    return unread === null ? combinedChange(file, (now as FileReadReply).isNew ? null : (now as FileReadReply).content!)
      : { together: false, why: `The file cannot be read now (${unread}). These are the edits, one by one:` };
  }

  onMount(() => {
    const reading = new AbortController();
    const { signal } = reading;
    dialog.focus();
    void read(signal).then(async (got) => {
      if (signal.aborted) return;
      changes = got;
      const waiting = [...got.files];
      await Promise.all(Array.from({ length: AT_ONCE }, async () => {
        for (let file = waiting.shift(); file && !signal.aborted; file = waiting.shift()) await combine(file, signal);
      }));
    }).catch((e: unknown) => { if (!signal.aborted) failure = e instanceof Error ? e.message : String(e); });
    return () => reading.abort();
  });

  function onKey(e: KeyboardEvent) {
    const copies = (e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'c';
    // The chat would stop its turn.
    if (e.key === 'Escape' || copies) e.stopPropagation();
    if (e.key === 'Escape') onClose();
  }

  const times = (n: number, one: string) => `${count(n)} ${one}${n === 1 ? '' : 's'}`;
  /** What nobody can list, said of this chat. */
  const unknown = $derived(changes && (changes.commands > 0
    ? `Files changed by a shell command or another program are not listed: ${agent} does not report them. This chat ran ${times(changes.commands, 'command')}.`
    : `Files changed by another program are not listed: ${agent} does not report them. This chat ran no commands.`));
</script>

<!-- svelte-ignore a11y_click_events_have_key_events -->
<div class="backdrop" role="presentation" onclick={onClose}>
  <!-- svelte-ignore a11y_click_events_have_key_events -->
  <div class="dialog" role="dialog" aria-modal="true" aria-label="Files this chat changed" tabindex="-1" bind:this={dialog}
    data-testid="chat-changes" onclick={(e) => e.stopPropagation()} onkeydown={onKey}>
    <header>
      <strong>{changes ? `${times(changes.files.length, 'file')} changed in this chat` : 'Files changed in this chat'}</strong>
      <button data-panel-close type="button" class="close" aria-label="Close" onclick={onClose}>×</button>
    </header>
    <!-- svelte-ignore a11y_no_noninteractive_tabindex (it scrolls) -->
    <div class="body" role="region" aria-label="Changes" tabindex="0">
      {#if failure}
        <p class="warn" role="alert">The changes could not be read: {failure}</p>
      {:else if !changes}
        <p class="muted" role="status">Reading the chat…</p>
      {:else}
        {#each changes.gaps as gap (gap)}<p class="warn" data-testid="chat-changes-gap">{showControls(gap)}</p>{/each}
        <p class="muted" data-testid="chat-changes-unknown">{unknown}</p>
        {#if changes.untold.length > 0}
          <div class="warn" data-testid="chat-changes-untold">
            <p>{changes.files.length === 0 ? `${agent} does not send what its edits change. ` : ''}Changed, but {agent} did not say how:</p>
            <ul>{#each changes.untold as what (what)}<li class="path">{showControls(what)}</li>{/each}</ul>
          </div>
        {:else if changes.files.length === 0}
          <p data-testid="chat-changes-none">{agent} reported no change to a file.</p>
        {/if}
        {#each changes.files as file (file.path)}
          {@const all = combined[file.path]}
          <details open data-testid="chat-changes-file" data-path={file.path}>
            <summary><span class="path">{showControls(file.path)}</span> <span class="muted">{times(file.edits.length, 'reported edit')}</span></summary>
            {#if !all || all.together}
              <ProposedChange change={all?.change ?? null} />
              {#if all?.note}<p class="muted" data-testid="chat-changes-note">{all.note}</p>{/if}
            {:else}
              <p class="warn" data-testid="chat-changes-apart">{showControls(all.why)}</p>
              {#each file.edits as edit, i (i)}
                <div class="edit" data-testid="chat-changes-edit">
                  {#each edit.passages as { before, after }, n (n)}
                    <ProposedChange change={changeBetween(before, after, before === null ? 'New file' : '', false)} />
                  {/each}
                  {#if edit.cut}<p class="muted">The change goes on: this is its beginning.</p>{/if}
                </div>
              {/each}
            {/if}
          </details>
        {/each}
      {/if}
    </div>
  </div>
</div>

<style>
  .backdrop { position: fixed; inset: 0; z-index: 1000; display: flex; align-items: center; justify-content: center;
    background: color-mix(in srgb, var(--bg-primary, #000) 55%, transparent); }
  .dialog { width: min(1000px, 92vw); max-height: 86vh; display: flex; flex-direction: column; background: var(--bg-secondary, var(--bg-primary));
    border: 1px solid var(--border); border-radius: 6px; outline: none; overflow: hidden; }
  header { display: flex; align-items: center; gap: 0.75rem; padding: 0.5rem 0.75rem; border-bottom: 1px solid var(--border); }
  strong { flex: 1; min-width: 0; }
  .close { background: transparent; border: none; color: inherit; cursor: pointer; font-size: 1.25rem; line-height: 1; }
  .body { padding: 0.5rem 0.75rem; overflow: auto; }
  p { margin: 0 0 0.4rem; overflow-wrap: anywhere; }
  ul { margin: 0 0 0.4rem; padding-left: 1.5rem; }
  details { margin: 0.75rem 0; }
  summary { cursor: pointer; margin-bottom: 0.3rem; }
  .edit { margin-bottom: 0.5rem; }
  .path { font-family: var(--font-mono); overflow-wrap: anywhere; }
  .muted { color: var(--text-muted); font-size: 0.9em; }
  .warn { color: var(--tx-warn); }
</style>
