<!--
  Any text file the tree and Markdown viewers do not claim — source, logs, CSV, config, a
  Makefile, an HTML page's source. Read through `view:readFile` on the owner's session and drawn by
  the app in the app's own theme, never handed to the frame: the frame renders what the file
  server LABELS the bytes, and most source types are labelled something Chromium downloads instead
  of showing (the sandbox then refuses the download and the pane stays empty).
-->
<script lang="ts">
  import { count } from '$lib/utils/formats.svelte';
  import { onMount, untrack } from 'svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import { baseName } from '$lib/utils/path-display';
  import type { ViewerCache } from '$lib/stores/desktop-overlay.svelte';

  interface Props {
    filePath: string;
    sessionId?: string | null;
    cache: ViewerCache | null;
    onCacheChange: (cache: ViewerCache | null) => void;
    onClose: () => void;
    /** Save the file to this computer (the viewer overlay's; absent where it cannot). */
    onSave?: () => void;
    /** Open the same file in the editor. Absent: no Edit button. */
    onEdit?: () => void;
    /** Shown as a toggle in the header (an HTML page's "Rendered" view). */
    altView?: { label: string; title: string; onSelect: () => void };
  }

  let { filePath, sessionId = null, cache, onCacheChange, onClose, onEdit, altView, onSave }: Props = $props();

  /** What a preview reads at most. The editor is the place for the whole of a larger file. */
  const MAX_PREVIEW_BYTES = 2 * 1024 * 1024;
  /** Above this many lines the gutter and per-line wrapping are dropped: one block of text. */
  const MAX_NUMBERED_LINES = 20_000;

  const mountedCache = untrack(() => cache);
  let content = $state<string | null>(mountedCache?.content ? mountedCache.content : null);
  let truncated = $state(mountedCache?.truncated ?? false);
  let totalSize = $state<number | null>(mountedCache?.totalSize ?? null);
  let error = $state<string | null>(null);
  let wrap = $state(false);
  let bodyEl = $state<HTMLDivElement | undefined>(undefined);

  const fileName = $derived(baseName(filePath));
  const lines = $derived(content === null ? [] : splitLines(content));
  const numbered = $derived(lines.length <= MAX_NUMBERED_LINES);

  function splitLines(text: string): string[] {
    const out = text.split(/\r\n|\n|\r/);
    // A final newline ends the last line; it does not start an empty one.
    if (out.length > 1 && out[out.length - 1] === '') out.pop();
    return out;
  }

  function sizeLabel(bytes: number): string {
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${count(bytes / 1024, 1)} KB`;
    return `${count(bytes / (1024 * 1024), 1)} MB`;
  }

  function save(scrollTop = bodyEl?.scrollTop ?? 0) {
    onCacheChange({
      ...(cache ?? { resolvedViewer: 'text', iframeUrl: '', searchTerm: '', expandedPaths: new Set<string>() }),
      resolvedViewer: cache?.resolvedViewer ?? 'text',
      content: content ?? '',
      truncated,
      totalSize: totalSize ?? undefined,
      scrollTop,
    });
  }

  onMount(() => {
    const lifetime = new AbortController();
    if (content === null) {
      void (async () => {
        const outcome = await tryRequest<{ content?: string; error?: string; truncated?: boolean; totalSize?: number }>(
          'view:readFile',
          { path: filePath, sessionId: sessionId ?? undefined, maxSize: MAX_PREVIEW_BYTES },
          { resultTypes: ['view:fileContent'], errorTypes: [], signal: lifetime.signal, timeoutMs: 15_000 }
        );
        if (lifetime.signal.aborted) return;
        if (!outcome.ok) {
          error = outcome.error.code === 'timeout' ? 'Timed out reading the file' : outcome.error.message;
          return;
        }
        if (outcome.value.error) {
          error = outcome.value.error;
          return;
        }
        content = outcome.value.content ?? '';
        truncated = outcome.value.truncated === true;
        totalSize = typeof outcome.value.totalSize === 'number' ? outcome.value.totalSize : null;
        save(0);
      })();
    } else {
      const top = mountedCache?.scrollTop ?? 0;
      requestAnimationFrame(() => { if (bodyEl) bodyEl.scrollTop = top; });
    }
    // Keyboard users land inside the viewer: arrows and Page keys scroll the text. Only when the
    // user opened it (center-focus claimOpen) — a restored viewer, or one an agent opened, shows
    // without taking the keyboard.
    requestAnimationFrame(() => {
      if (bodyEl && centerFocus.claimOpen(bodyEl, 'viewer')) bodyEl.focus({ preventScroll: true });
    });
    return () => {
      lifetime.abort();
      if (content !== null) save();
    };
  });
</script>

<div class="text-viewer" data-testid="text-viewer">
  <div class="viewer-header">
    <span class="file-name" title={filePath}>{fileName}</span>
    <span class="meta">
      {#if content !== null}{count(lines.length)} {lines.length === 1 ? 'line' : 'lines'}{/if}{#if totalSize !== null}{' '}· {sizeLabel(totalSize)}{/if}
    </span>
    <span class="spacer"></span>
    {#if altView}
      <button type="button" class="hdr-btn" title={altView.title} onclick={altView.onSelect}>{altView.label}</button>
    {/if}
    <button type="button" class="hdr-btn" aria-pressed={wrap} title="Wrap long lines" onclick={() => (wrap = !wrap)}>Wrap</button>
    {#if onEdit}
      <button type="button" class="hdr-btn" title="Open in the editor" onclick={onEdit}>Edit</button>
    {/if}
    {#if onSave}<button type="button" class="hdr-btn" data-testid="viewer-save" title="Save a copy of this file to this computer's Downloads folder" onclick={onSave}>Save to computer</button>{/if}
    <button data-panel-close type="button" class="hdr-btn" title="Close (Esc)" onclick={onClose}>Close</button>
  </div>

  {#if truncated && totalSize !== null}
    <div class="notice" role="status">
      Showing the first {sizeLabel(MAX_PREVIEW_BYTES)} of {sizeLabel(totalSize)}.{#if onEdit}{' '}Open it in the editor for the rest.{/if}
    </div>
  {/if}

  <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
  <div class="body" class:wrap bind:this={bodyEl} tabindex="0" role="document" aria-label={fileName}>
    {#if error}
      <div class="state error" role="alert">{error}</div>
    {:else if content === null}
      <div class="state"><span class="spinner"></span> Reading {fileName}…</div>
    {:else if content === ''}
      <div class="state">This file is empty.</div>
    {:else if numbered}
      <div class="lines" style:--gutter="{String(lines.length).length + 1}ch">
        {#each lines as line, i (i)}
          <div class="ln"><span class="no" aria-hidden="true">{i + 1}</span><span class="tx">{line || ' '}</span></div>
        {/each}
      </div>
    {:else}
      <pre class="plain">{content}</pre>
    {/if}
  </div>
</div>

<style>
  .text-viewer { display: flex; flex-direction: column; flex: 1; min-height: 0; }
  .viewer-header {
    display: flex; align-items: center; gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-sm);
    background: linear-gradient(90deg, var(--bg-tertiary) 0%, color-mix(in srgb, var(--accent) 15%, var(--bg-tertiary)) 100%);
    border-bottom: 1px solid var(--accent);
    font-family: var(--font-mono); flex-shrink: 0;
  }
  .file-name { color: var(--accent); font-weight: 500; font-size: 0.9em; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .meta { color: var(--fg-muted); font-size: 0.8em; white-space: nowrap; }
  .spacer { flex: 1; }
  .hdr-btn {
    padding: 4px 10px; border: 1px solid var(--border-color); border-radius: 4px;
    font: inherit; font-size: 0.85em; cursor: pointer;
    background: var(--bg-secondary); color: var(--fg-secondary);
  }
  .hdr-btn:hover { background: var(--bg-hover); color: var(--fg-primary); }
  .hdr-btn[aria-pressed='true'] { color: var(--accent); border-color: var(--accent); }
  .notice {
    padding: 4px var(--spacing-sm); font-size: 0.8em; color: var(--fg-secondary);
    background: color-mix(in srgb, var(--intent-warning, #c90) 12%, var(--bg-secondary));
    border-bottom: 1px solid var(--border-color);
  }
  .body {
    flex: 1; min-height: 0; overflow: auto; outline: none;
    font-family: var(--font-mono); font-size: calc(13 * var(--px)); line-height: 1.45;
    color: var(--fg-primary); background: var(--bg-primary);
  }
  .body:focus-visible { box-shadow: inset 0 0 0 2px color-mix(in srgb, var(--accent) 50%, transparent); }
  .lines { min-width: max-content; padding: 4px 0; }
  .wrap .lines { min-width: 0; }
  .ln { display: flex; content-visibility: auto; contain-intrinsic-size: auto 1.45em; }
  .no {
    flex: 0 0 var(--gutter); padding: 0 1ch 0 0.5ch; text-align: right; user-select: none;
    color: var(--fg-muted); position: sticky; left: 0; background: var(--bg-primary);
    border-right: 1px solid var(--border-color); margin-right: 1ch;
  }
  .tx { white-space: pre; tab-size: 4; }
  .wrap .tx { white-space: pre-wrap; overflow-wrap: anywhere; min-width: 0; }
  .plain { margin: 0; padding: 4px 1ch; white-space: pre; tab-size: 4; }
  .wrap .plain { white-space: pre-wrap; overflow-wrap: anywhere; }
  .state { display: flex; align-items: center; justify-content: center; gap: 8px; height: 100%; color: var(--fg-secondary); }
  .state.error { color: var(--intent-error); }
  .spinner {
    width: 14px; height: 14px; border: 2px solid var(--border-color); border-top-color: var(--accent);
    border-radius: 50%; animation: spin 0.8s linear infinite;
  }
  @keyframes spin { to { transform: rotate(360deg); } }
</style>
