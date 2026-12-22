<script lang="ts">
  import { onMount } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { interruptions } from '$lib/stores/interruptions.svelte';
  import { buildClientState } from '$lib/utils/report-client-state';
  import { focusTrap } from '$lib/utils/focus-trap';

  interface Props {
    onClose: () => void;
  }

  let { onClose }: Props = $props();

  const categories = [
    { id: 'bug', label: 'Something is broken' },
    { id: 'crash', label: 'It crashed or froze' },
    { id: 'performance', label: 'It is slow' },
    { id: 'idea', label: 'Idea or request' },
    { id: 'other', label: 'Something else' },
  ];

  let category = $state('bug');
  let title = $state('');
  let description = $state('');
  let includeEnvironment = $state(true);
  let includeLog = $state(true);
  let includeClientState = $state(true);
  let redact = $state(true);

  let preview = $state<string | null>(null);
  let savedPath = $state<string | null>(null);
  let notice = $state<string | null>(null);
  let busy = $state(false);

  // Cancels an in-flight preview or save when the form closes: the reply has nowhere to go.
  const lifetime = new AbortController();
  onMount(() => {
    function onKey(event: KeyboardEvent) {
      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        onClose();
      }
    }
    window.addEventListener('keydown', onKey, { capture: true });
    return () => {
      window.removeEventListener('keydown', onKey, { capture: true });
      lifetime.abort();
    };
  });

  function payload(): Record<string, unknown> {
    return {
      title, description, category,
      includeEnvironment, includeLog, includeClientState, redact,
      clientState: includeClientState
        ? buildClientState({
            desktops: desktopStore.desktops,
            interruptions: interruptions.interruptions,
            activeDesktopIndex: desktopStore.desktops.findIndex((d) => d.id === desktopStore.activeDesktop?.id),
          })
        : undefined,
    };
  }

  async function runPreview() {
    busy = true; notice = null; savedPath = null;
    const out = await tryRequest<{ markdown: string }>('report:preview', payload(), { signal: lifetime.signal });
    busy = false;
    if (out.ok) preview = out.value.markdown;
    else notice = out.error.message;
  }

  async function save() {
    busy = true; notice = null;
    const out = await tryRequest<{ path: string }>('report:save', payload(), { signal: lifetime.signal });
    busy = false;
    if (out.ok) savedPath = out.value.path;
    else notice = out.error.message;
  }

  async function copy() {
    if (preview === null) await runPreview();
    if (preview === null) return;
    try {
      await navigator.clipboard.writeText(preview);
      notice = 'Copied to the clipboard.';
    } catch {
      notice = 'The clipboard is not available here. Use Save instead.';
    }
  }
</script>

<div class="overlay" role="dialog" aria-modal="true" aria-label="Report a problem" tabindex="-1" use:focusTrap>
  <div class="card">
    <h2>Report a problem</h2>
    <p class="lead">
      This builds a report on your machine. Nothing is sent anywhere: you read it, then save it or copy it.
    </p>

    <label class="field">
      <span>What kind of problem?</span>
      <select bind:value={category}>
        {#each categories as c (c.id)}<option value={c.id}>{c.label}</option>{/each}
      </select>
    </label>

    <label class="field">
      <span>Title</span>
      <input type="text" bind:value={title} maxlength="200" placeholder="A few words" />
    </label>

    <label class="field">
      <span>What happened? What did you expect?</span>
      <textarea bind:value={description} rows="5"></textarea>
    </label>

    <fieldset class="include">
      <legend>Include</legend>
      <label><input type="checkbox" bind:checked={includeEnvironment} /> Version, operating system and instance</label>
      <label><input type="checkbox" bind:checked={includeLog} /> The last 200 lines of the diagnostic log</label>
      <label><input type="checkbox" bind:checked={includeClientState} /> Recent errors, interrupted sessions and the shape of the layout (no terminal contents)</label>
      <label class="redact"><input type="checkbox" bind:checked={redact} /> Hide my user name, home folder, host name, tokens, e-mail and IP addresses</label>
    </fieldset>

    {#if preview !== null}
      <pre class="preview" aria-label="Report preview">{preview}</pre>
    {/if}

    {#if savedPath}
      <p class="ok" role="status">Saved to <code>{savedPath}</code></p>
    {/if}
    {#if notice}
      <p class="note" role="status">{notice}</p>
    {/if}

    <div class="actions">
      <button data-panel-close type="button" onclick={onClose}>Close</button>
      <span class="spacer"></span>
      <button type="button" disabled={busy} onclick={runPreview}>Preview</button>
      <button type="button" disabled={busy} onclick={copy}>Copy</button>
      <button type="button" class="primary" disabled={busy} onclick={save}>Save</button>
    </div>
  </div>
</div>

<style>
  .overlay {
    position: fixed;
    inset: 0;
    z-index: 2000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }
  .card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 20px 24px;
    width: min(640px, 92%);
    max-height: 90vh;
    overflow-y: auto;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }
  h2 { margin: 0 0 8px; font-size: 1.1em; font-weight: 600; }
  .lead { margin: 0 0 12px; color: var(--text-muted); }
  .field { display: flex; flex-direction: column; gap: 4px; margin-bottom: 10px; }
  .field span { font-size: 0.85em; color: var(--text-muted); }
  input[type='text'], select, textarea {
    font: inherit;
    padding: 6px 8px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-raised);
    color: inherit;
  }
  .include { border: 1px solid var(--border); border-radius: 4px; margin: 0 0 10px; padding: 8px 10px; }
  .include legend { font-size: 0.85em; color: var(--text-muted); padding: 0 4px; }
  .include label { display: block; padding: 2px 0; }
  .preview {
    max-height: 240px;
    overflow: auto;
    margin: 0 0 10px;
    padding: 8px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-raised);
    font-size: 0.8em;
    white-space: pre-wrap;
  }
  .ok, .note { margin: 0 0 8px; }
  .actions { display: flex; gap: 8px; align-items: center; }
  .spacer { flex: 1; }
  button {
    font: inherit;
    padding: 6px 14px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-raised);
    color: inherit;
    cursor: pointer;
  }
  button.primary { background: var(--accent, #0b6bcb); color: var(--text-on-accent); border-color: transparent; }
  button:disabled { opacity: 0.6; cursor: default; }
</style>
