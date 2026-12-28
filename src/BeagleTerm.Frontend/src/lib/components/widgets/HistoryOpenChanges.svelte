<script lang="ts">
  /** The changes of one file that is not committed, to choose what goes into the selected commit. Only the draft changes here. */
  import { onMount } from 'svelte';
  import type { GitClient } from '$lib/stores/git';
  import { count, extractChanges, str, type OpenFile } from './git-history';
  import type { Chosen } from './history-edit';
  import type { ChangedPart } from './history-split';
  import HistoryParts from './HistoryParts.svelte';

  interface Props {
    client: GitClient;
    file: OpenFile;
    /** What the selected commit is called, or null without one that can take a change. */
    target: string | null;
    disabled: boolean;
    onPut: (chosen: Chosen) => void;
    onClose: () => void;
  }

  let { client, file, target, disabled, onPut, onClose }: Props = $props();

  let read = $state.raw<{ parts: ChangedPart[]; diff: string } | null>(null);
  let problem = $state<string | null>(null);
  let chosen = $state.raw<ReadonlySet<string>>(new Set());
  let section: HTMLElement;

  const ids = $derived(read?.parts.map((_, i) => `${i}`) ?? []);
  const canPut = $derived(!disabled && target !== null && chosen.size > 0);

  onMount(() => {
    let gone = false;
    section.focus();
    void client.call('git:historyChanges', { path: file.path }).then((outcome) => {
      if (gone) return;
      const parts = outcome.ok ? extractChanges(outcome.value)?.[0]?.parts : undefined;
      const diff = outcome.ok ? str(outcome.value.diff) : '';
      if (parts?.length && diff) {
        read = { parts, diff };
        // What was chosen before, if it is still about these texts.
        if (file.diff === diff) chosen = new Set(file.parts?.map(String));
      } else {
        problem = outcome.ok ? 'This file can only go in whole: its type or mode changed too, it is not text or too large, or git could not read it.' : outcome.error.message;
      }
    });
    return () => { gone = true; };
  });

  function put(): void {
    if (!read || !canPut) return;
    // Also when it is all of them: the file can have more by now.
    onPut({ parts: [...chosen].map(Number).sort((a, b) => a - b), diff: read.diff });
  }

  function onkeydown(event: KeyboardEvent): void {
    if (event.key === 'Escape') onClose();
    else if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) put();
    else return;
    event.preventDefault();
    event.stopPropagation();
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<section bind:this={section} tabindex="-1" aria-label="Changes in {file.path}" {onkeydown}>
  {#if problem}
    <p role="alert">{problem}</p>
  {:else if !read}
    <p class="muted" role="status">Reading its changes…</p>
  {:else}
    <div class="list">
      <HistoryParts
        path={file.path}
        parts={read.parts}
        {ids}
        {chosen}
        {disabled}
        onChoose={(id, on) => { chosen = new Set(on ? [...chosen, id] : [...chosen].filter((c) => c !== id)); }}
      />
    </div>
  {/if}
  <div class="actions">
    {#if read}
      <button type="button" title="Put into this commit (Ctrl+Enter)" disabled={!canPut} onclick={put}>Put chosen changes into this commit</button>
      <span class="muted" aria-live="polite">{chosen.size} of {count(ids.length, 'change')} chosen. {target === null ? 'Choose a commit for them.' : `They go into “${target}”${chosen.size === ids.length ? '' : '; the rest stays uncommitted'}.`}</span>
    {/if}
    <button type="button" title="Cancel (Escape)" onclick={onClose}>Cancel</button>
  </div>
</section>

<style>
  section { display: grid; flex-basis: 100%; gap: 4px; min-width: 0; padding: 6px 8px; background: var(--surface-raised); border-radius: 4px; }
  section:focus { outline: none; }
  p { margin: 0; }
  .muted { color: var(--text-muted); }
  .list { max-height: 420px; overflow: auto; }
  .actions { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  button {
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
