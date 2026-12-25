<script lang="ts">
  /**
   * A command's synopsis and examples, on hover over the command of a finished block. Read from the session the
   * block ran on (`sm:form-read`, the form's own reader, cached by the daemon), once per card; clicking an example
   * puts it on that session's command line.
   */
  import { onDestroy } from 'svelte';
  import { readForm } from '../forms/form-model';
  import { prefillInput } from '../object-grid/grid-client';
  import type { CommandFormSchema } from '$lib/types/command-form';

  interface Props {
    line: string;
    sessionManagerId?: string;
    onClose: () => void;
  }

  let { line, sessionManagerId, onClose }: Props = $props();

  let form = $state<CommandFormSchema | null>(null);
  let phase = $state<'loading' | 'ready' | 'none'>('loading');
  const controller = new AbortController();
  onDestroy(() => controller.abort());

  void (async () => {
    const outcome = await readForm(sessionManagerId, { line }, controller.signal);
    if (controller.signal.aborted) return;
    form = outcome.ok ? outcome.form : null;
    phase = form && !form.noParameters ? 'ready' : 'none';
  })();

  async function use(code: string) {
    onClose();
    if (await prefillInput(sessionManagerId, code)) return;
    const { desktopStore } = await import('$lib/stores/desktop.svelte');
    desktopStore.addSystemError(code, 'Not inserted: the session this help was read from is no longer connected.');
  }
</script>

<div class="help-card" role="tooltip" data-testid="help-card">
  {#if phase === 'loading'}
    <div class="muted">Reading help…</div>
  {:else if phase === 'none' || !form}
    <div class="muted">No help for this command.</div>
  {:else}
    <div class="head"><span class="name">{form.name}</span>{#if form.module}<span class="muted">{' '}· {form.module}</span>{/if}</div>
    {#if form.synopsis}<div class="synopsis">{form.synopsis}</div>{/if}
    {#if form.examples.length > 0}
      <div class="examples">
        {#each form.examples.slice(0, 3) as ex, i (i)}
          <button type="button" class="example" title="Put this on the command line" data-testid="help-card-example" onclick={() => use(ex.code)}>
            {#if ex.title}<span class="ex-title">{ex.title}</span>{/if}
            <code>{ex.code}</code>
          </button>
        {/each}
      </div>
    {:else if !form.synopsis}
      <div class="muted">No help is installed for {form.name}. Update-Help installs it.</div>
    {/if}
  {/if}
</div>

<style>
  .help-card { position: absolute; z-index: 50; top: 100%; left: 0; margin-top: 4px; width: min(520px, 90vw); padding: 8px 10px;
    background: var(--surface-overlay, #1e1e1e); border: 1px solid var(--border-color, #444); border-radius: 6px; box-shadow: 0 4px 16px rgba(0,0,0,.4);
    font-size: calc(12 * var(--px)); color: var(--text-primary, #ddd); }
  .head .name { font-family: var(--font-mono, monospace); font-weight: 600; }
  .synopsis { margin: 4px 0; }
  .muted { opacity: 0.6; }
  .examples { display: flex; flex-direction: column; gap: 4px; margin-top: 6px; }
  .example { text-align: left; background: var(--surface-raised, #151515); border: 1px solid transparent; border-radius: 3px; color: inherit;
    padding: 4px 6px; cursor: pointer; display: flex; flex-direction: column; gap: 2px; }
  .example:hover { border-color: var(--accent, #6af); }
  .ex-title { opacity: 0.7; font-size: calc(11 * var(--px)); }
  code { font-family: var(--font-mono, monospace); white-space: pre-wrap; }
</style>
