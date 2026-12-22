<script lang="ts">
  /**
   * A result drawn through the user's object stylesheet (Strata CSS → HTML, rendered on the daemon that holds the
   * objects). Re-drawn when the stylesheet changes — that is the hot reload: Settings is the stylesheet's one home and
   * every render carries it. Rows the daemon no longer retains are counted, not silently left out.
   */
  import type { ColumnDef, ObjectData } from '$lib/types';
  import { objectStylesheet } from '$lib/stores/object-preferences.svelte';
  import { settingsDialog } from '$lib/stores/settings-dialog.svelte';
  import { renderStyled, sanitizeStyledHtml, type StyleDiagnostic } from './styled-view';

  interface Props {
    objects: ObjectData[];
    columns: ColumnDef[];
    sessionManagerId?: string;
  }

  let { objects, columns, sessionManagerId }: Props = $props();

  let html = $state('');
  let error = $state<string | null>(null);
  let loading = $state(true);
  let note = $state<string | null>(null);
  let diagnostics = $state<StyleDiagnostic[]>([]);

  $effect(() => {
    const stylesheet = objectStylesheet.value;
    const rowIds = objects.map(o => o.id);
    const names = columns.map(c => c.name);
    const sm = sessionManagerId;
    const controller = new AbortController();
    loading = true;
    void (async () => {
      const outcome = await renderStyled(sm, rowIds, names, stylesheet, controller.signal);
      if (controller.signal.aborted) return;
      if (!outcome.ok) {
        error = outcome.error;
        html = '';
        note = null;
        diagnostics = [];
      } else {
        const clean = await sanitizeStyledHtml(outcome.value.html);
        if (controller.signal.aborted) return;
        error = null;
        html = clean;
        diagnostics = outcome.value.diagnostics;
        const parts: string[] = [];
        if (outcome.value.missing.length > 0) parts.push(`${outcome.value.missing.length} row(s) are no longer held by the session; run the command again to style them`);
        if (outcome.value.truncated) parts.push(`showing the first ${outcome.value.rows}`);
        note = parts.length > 0 ? parts.join(' · ') : null;
      }
      loading = false;
    })();
    return () => controller.abort();
  });

  const errorCount = $derived(diagnostics.filter(d => d.severity === 'error').length);
</script>

<div class="styled-result" data-testid="styled-result">
  {#if error}
    <div class="styled-error" data-testid="styled-error">{error}</div>
  {:else if loading && !html}
    <div class="styled-loading">Styling…</div>
  {:else}
    <!-- Built on the daemon from typed values with every text encoded, then sanitized to table markup here. -->
    <div class="styled-html">{@html html}</div>
  {/if}
  {#if note || diagnostics.length > 0}
    <div class="styled-foot">
      {#if note}<span data-testid="styled-note">{note}</span>{/if}
      {#if diagnostics.length > 0}
        <button type="button" class="styled-diag" data-testid="styled-diagnostics"
          title={diagnostics.slice(0, 5).map(d => `${d.line}:${d.column} ${d.message}`).join('\n')}
          onclick={() => settingsDialog.open({ category: 'objects' })}>
          {errorCount > 0 ? `${errorCount} stylesheet error${errorCount === 1 ? '' : 's'}` : `${diagnostics.length} stylesheet warning${diagnostics.length === 1 ? '' : 's'}`}
        </button>
      {/if}
    </div>
  {/if}
</div>

<style>
  .styled-result { font-family: var(--font-mono, monospace); font-size: calc(12 * var(--px)); }
  .styled-html { overflow-x: auto; }
  .styled-html :global(table.strata-result) { border-collapse: collapse; }
  .styled-html :global(table.strata-result th) {
    text-align: left; font-weight: 600; color: var(--text-muted, #9aa); padding: 2px 12px 2px 4px;
    border-bottom: 1px solid var(--border-color, #333);
  }
  .styled-html :global(table.strata-result td) { padding: 1px 12px 1px 4px; vertical-align: top; }
  .styled-error { color: var(--ansi-red, #f44); padding: 4px; }
  .styled-loading { opacity: 0.6; padding: 4px; }
  .styled-foot { display: flex; gap: 12px; padding: 4px; font-size: calc(11 * var(--px)); opacity: 0.8; }
  .styled-diag { background: none; border: none; color: var(--ansi-yellow, #dd8); cursor: pointer; padding: 0; font: inherit; text-decoration: underline; }
</style>
