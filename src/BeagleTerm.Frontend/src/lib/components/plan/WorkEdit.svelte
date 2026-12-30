<script lang="ts">
  /** Changes the title and the prompt of an item that waits. Made anew for each item; what was typed goes with it. */
  import './plan-parts.css';
  import { onMount } from 'svelte';
  import { MAX_PROMPT_CHARS, MAX_TITLE_CHARS } from '$lib/utils/backlog';
  import type { WorkRow } from '$lib/utils/work-list';
  import { workActs } from '$lib/stores/work-acts.svelte';

  interface Props { row: WorkRow; busy: boolean; onDone: () => void }
  let { row, busy, onDone }: Props = $props();

  // As it was when the form was opened: only what the user changed is sent.
  // svelte-ignore state_referenced_locally
  const was = { title: row.item.title, prompt: row.item.prompt };
  let title = $state(was.title);
  let prompt = $state(was.prompt);
  let field: HTMLInputElement;
  onMount(() => field.focus());

  const change = $derived({
    ...(title.trim() !== was.title ? { title: title.trim() } : {}),
    ...(prompt !== was.prompt ? { prompt } : {})
  });
  /** Its host keeps what it has when one is empty. */
  const lacks = $derived(!title.trim() ? 'It needs a title.' : was.prompt.trim() && !prompt.trim() ? 'Write what the agent should do.' : null);
  const isChanged = $derived('title' in change || 'prompt' in change);
  const replans = $derived('prompt' in change && !!row.item.planning && (row.item.planning.plan !== null || row.item.planning.now));
  const overtaken = $derived(row.item.title !== was.title || row.item.prompt !== was.prompt);

  async function save() {
    if (busy || lacks) return;
    if (!isChanged || await workActs.edit(row, change)) onDone();
  }
  function onkeydown(e: KeyboardEvent) {
    if (e.isComposing) return;
    // Esc leaves the form first, then the detail.
    if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); onDone(); }
    else if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); void save(); }
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions (Esc and Ctrl+Enter for the whole form) -->
<form aria-label="Edit this work" data-testid="work-edit-form" onsubmit={(e) => { e.preventDefault(); void save(); }} {onkeydown}>
  <label><span>Title</span><input type="text" maxlength={MAX_TITLE_CHARS} bind:this={field} bind:value={title} data-testid="work-edit-title" /></label>
  <label><span>What should the agent do?</span><textarea rows="8" maxlength={MAX_PROMPT_CHARS} bind:value={prompt} data-testid="work-edit-prompt"></textarea></label>
  <div role="status">
    {#if replans}<p data-testid="work-edit-replans">Its plan was written for the old text. When you save, it is planned again.</p>{/if}
    {#if overtaken}<p data-testid="work-edit-overtaken">It was changed somewhere else since you opened this. Saving puts what you wrote here in its place.</p>{/if}
    {#if lacks}<p>{lacks}</p>{/if}
  </div>
  <div class="acts">
    <button type="submit" class="plan-btn primary" disabled={busy || !!lacks} data-testid="work-edit-save">Save</button>
    <button type="button" class="plan-btn" data-testid="work-edit-cancel" onclick={onDone}>Cancel</button>
  </div>
</form>

<style>
  form { display: grid; gap: 10px; margin: 16px 0; }
  label { display: grid; gap: 3px; min-width: 0; }
  label > span { font-size: 0.86em; color: var(--text-muted); }
  input, textarea { width: 100%; min-height: 34px; padding: 6px 9px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--surface-base); color: inherit; font: inherit; }
  textarea { resize: vertical; line-height: 1.4; }
  p { margin: 0 0 4px; line-height: 1.4; }
  .acts { display: flex; gap: 6px; }
  :global([data-input-mode='touch']) :is(input, textarea) { min-height: 44px; }
</style>
