<script lang="ts">
  /**
   * A terminal's files on the phone (DESIGN.md "Files"): browse its host from where the terminal stands, view a file
   * (highlighted text, a picture, a video, a sound or a page, a cut preview that says it is one, a binary file named as such), and make a
   * small edit and save it. The rules live in `file-browser.svelte.ts` and the host; this only draws them, full screen
   * and in one column so it reads the same in portrait and landscape.
   */
  import { onDestroy, onMount } from 'svelte';
  import { formatBytes } from '$lib/utils/format-bytes';
  import { baseName } from '$lib/utils/path-display';
  import { lazyModule } from '$lib/utils/lazy-module';
  import { closePanel } from '$lib/utils/panel-close';
  import { fitVisualViewport } from '../visual-viewport';
  import { isDirectory, type FileEntry } from '../file-view-model';
  import type { FileBrowserStore } from '../file-browser.svelte';

  interface Props {
    browser: FileBrowserStore;
    /** A path to open first, as the terminal printed it (one tapped there), else where the terminal stands. */
    initialPath?: string;
    onclose: () => void;
    /** Offers a file to be saved on this phone. */
    onsave: (path: string) => void;
  }

  let { browser, initialPath = '', onclose, onsave }: Props = $props();

  // CodeMirror is loaded the first time a file is opened, never with the phone's first paint.
  const loadCodeView = lazyModule(() => import('./CodeView.svelte'));

  onMount(() => {
    // svelte-ignore state_referenced_locally
    const first = initialPath;
    // Opened again without a path: the folder it was left at (a closed file is not reopened).
    if (first) void browser.openPrinted(first);
    else if (!browser.dir) void browser.start();
  });
  onDestroy(() => browser.stop());

  const file = $derived(browser.file);
  const edit = $derived(browser.edit);

  // The element could not show the file: a kind of video this phone does not play, or the way to the computer is down.
  let unshown = $state<string | null>(null);
  const shown = $derived(file?.kind === 'shown' ? file.shown : null);
  const cannotShow = () => (unshown = shown?.url ?? null);

  let canvas = $state<HTMLCanvasElement | null>(null);
  // An image is decoded in the page and drawn here (the web host's CSP refuses blob: images).
  $effect(() => {
    const f = browser.file;
    if (!canvas || f?.kind !== 'image') return;
    canvas.width = f.bitmap.width;
    canvas.height = f.bitmap.height;
    canvas.getContext('2d')?.drawImage(f.bitmap, 0, 0);
  });

  /**
   * The X and Back close in one press (panel-close.ts). Unsaved changes are kept on this phone and offered back
   * when the file is opened again; only when they cannot be kept (storage full) does the one question name them.
   */
  function loses(): string | null {
    const name = browser.keepForClose();
    return name ? `your unsaved changes to ${name}` : null;
  }

  function back(): void {
    closePanel({ loses, close: () => (file || browser.opening ? browser.closeFile() : onclose()) });
  }

  function close(): void {
    closePanel({ loses, close: onclose });
  }

  function entryMeta(e: FileEntry): string {
    if (isDirectory(e)) return 'Folder';
    if (e.broken) return 'Broken link';
    return formatBytes(e.size);
  }

  let copied = $state<'yes' | 'no' | null>(null);
  async function copyDraft(): Promise<void> {
    try {
      await navigator.clipboard.writeText(edit?.draft ?? '');
      copied = 'yes';
    } catch {
      copied = 'no';
    }
  }
</script>

{#snippet save(path: string)}
  <button type="button" class="primary" onclick={() => onsave(path)} data-testid="file-viewer-save">Download to this phone</button>
{/snippet}

<section class="browser" use:fitVisualViewport data-testid="mobile-file-browser" aria-label="Files">
  {#if file || browser.opening}
    <header class="bar">
      <button type="button" class="icon" onclick={back} aria-label="Back to the folder" data-testid="file-viewer-back" data-panel-close>‹</button>
      <div class="title">
        <span class="name" data-testid="file-viewer-name">{file?.name ?? ''}</span>
        {#if file?.kind === 'text' && edit && browser.dirty}<span class="dirty" data-testid="file-viewer-dirty">Unsaved</span>{/if}
      </div>
      {#if file?.kind === 'text'}
        {#if edit}
          {#if browser.dirty}
            <button type="button" class="ghost" onclick={() => { if (confirm(`Discard your changes to ${file.name}? They are not saved anywhere.`)) browser.discard(); }}
              data-testid="file-editor-discard">Discard</button>
          {:else}
            <button type="button" class="ghost" onclick={() => browser.discard()} data-testid="file-editor-done">Done</button>
          {/if}
          <button type="button" class="primary" disabled={!browser.dirty || edit.saving || !!edit.conflict}
            onclick={() => void browser.save()} data-testid="file-editor-save">{edit.saving ? 'Saving…' : 'Save'}</button>
        {:else if !browser.editRefusal}
          <button type="button" class="primary" onclick={() => browser.beginEdit()} data-testid="file-viewer-edit">Edit</button>
        {/if}
      {:else if file?.kind === 'shown' && file.asText}
        <button type="button" class="ghost" onclick={() => void browser.showText()} data-testid="file-viewer-as-text">Show the text</button>
      {/if}
    </header>

    {#if file?.kind === 'text'}
      {#if file.note}<p class="note" role="note" data-testid="file-viewer-truncated">{file.note}</p>{/if}
      {#if !edit && browser.editRefusal && !file.note}
        <p class="note muted" data-testid="file-viewer-readonly">{browser.editRefusal}</p>
      {/if}
      {#if edit?.conflict}
        <div class="banner conflict" role="alert" data-testid="file-editor-conflict">
          <p>{edit.status?.text ?? 'This file changed on disk since you opened it. Your changes have not been saved.'}</p>
          <div class="actions">
            <button type="button" class="primary" onclick={() => void browser.reload()} data-testid="file-editor-reload">Reload from disk</button>
            <button type="button" class="ghost" onclick={() => void copyDraft()} data-testid="file-editor-copy">Copy my changes</button>
          </div>
          <p class="small">Reloading discards your changes on this phone. They are kept until you reload or discard them.</p>
          {#if copied}<p class="small" role="status">{copied === 'yes' ? 'Copied.' : 'This browser would not copy them.'}</p>{/if}
        </div>
      {:else if edit?.status}
        <p class="banner" data-kind={edit.status.kind} role="status" data-testid="file-editor-status">{edit.status.text}</p>
      {/if}
      <div class="body code-body">
        {#await loadCodeView()}
          <p class="note muted">Opening…</p>
        {:then mod}
          {@const CodeView = mod.default}
          <CodeView path={file.path} text={edit ? edit.draft : file.read.content} editable={!!edit && !edit.saving}
            onchange={(t: string) => browser.setDraft(t)} />
        {:catch}
          <pre class="plain" data-testid="mobile-code-view">{edit ? edit.draft : file.read.content}</pre>
        {/await}
      </div>
    {:else if file?.kind === 'image'}
      <p class="note muted">{formatBytes(file.size)} · {file.bitmap.width} × {file.bitmap.height}</p>
      <div class="body image-body">
        <canvas bind:this={canvas} class="image" data-testid="file-viewer-image" aria-label={file.name}></canvas>
      </div>
    {:else if file?.kind === 'shown' && shown}
      {#if unshown === shown.url}
        <div class="body empty" role="alert" data-testid="file-viewer-unshown">
          <p>This phone could not show {file.name} ({formatBytes(file.size)}). This phone may not know this kind of file, the file may have changed, or the connection to your computer was lost.</p>
          <div class="actions">
            <button type="button" class="ghost" onclick={() => void browser.openPath(file.path)} data-testid="file-viewer-again">Try again</button>
            {@render save(file.path)}
          </div>
        </div>
      {:else if shown.as === 'page'}
        <!-- The web host sends the page as a sandbox too; no scripts run in it and it loads nothing from elsewhere. -->
        <iframe class="page" src={shown.url} title={file.name} sandbox="" data-testid="file-viewer-page"></iframe>
      {:else}
        <p class="note muted">{formatBytes(file.size)}</p>
        <div class="body image-body">
          {#if shown.as === 'image'}
            <img class="image" src={shown.url} alt={file.name} onerror={cannotShow} data-testid="file-viewer-picture" />
          {:else if shown.as === 'video'}
            <!-- svelte-ignore a11y_media_has_caption -->
            <video class="image" src={shown.url} controls playsinline preload="metadata" aria-label={file.name} onerror={cannotShow} data-testid="file-viewer-video"></video>
          {:else}
            <audio class="sound" src={shown.url} controls preload="metadata" aria-label={file.name} onerror={cannotShow} data-testid="file-viewer-audio"></audio>
          {/if}
        </div>
      {/if}
    {:else if file?.kind === 'binary'}
      <div class="body empty" data-testid="file-viewer-binary">
        <p>This is a binary file ({formatBytes(file.size)}), so it is not shown as text.</p>
        <p class="small">{file.reason}</p>
        <div class="actions">{@render save(file.path)}</div>
      </div>
    {:else if file?.kind === 'error'}
      <div class="body empty" role="alert" data-testid="file-viewer-error"><p>{file.text}</p></div>
    {:else}
      <div class="body empty"><p class="muted">Opening…</p></div>
    {/if}
  {:else}
    <header class="bar">
      <button type="button" class="icon" onclick={close} aria-label="Close files" data-testid="file-browser-close" data-panel-close>✕</button>
      <div class="title path" title={browser.dir?.path ?? ''}>
        <bdi data-testid="file-browser-path">{browser.dir?.path ?? ''}</bdi>
      </div>
      <button type="button" class="ghost" onclick={() => void browser.up()} disabled={!browser.dir || browser.listing}
        aria-label="Up one folder" data-testid="file-browser-up">Up</button>
    </header>

    {#if browser.drafts.length}
      <div class="drafts" data-testid="file-browser-drafts">
        <p class="small">Unsaved changes on this phone</p>
        {#each browser.drafts as d (d.path)}
          <button type="button" class="draft" onclick={() => void browser.openPath(d.path)} data-testid="file-browser-draft">
            <span class="name">{baseName(d.path)}</span><span class="meta">{d.path}</span>
          </button>
        {/each}
      </div>
    {/if}

    <div class="body list-body">
      {#if browser.error}
        <p class="note error" role="alert" data-testid="file-browser-error">{browser.error}</p>
      {:else if !browser.dir}
        <p class="note muted">Looking…</p>
      {:else}
        {#if browser.dir.truncated}
          <p class="note" data-testid="file-browser-truncated">This folder is very large: only its first {browser.dir.entries.length} entries are shown.</p>
        {/if}
        {#if browser.dir.entries.length === 0}
          <p class="note muted" data-testid="file-browser-empty">This folder is empty.</p>
        {/if}
        <ul class="entries" aria-busy={browser.listing}>
          {#each browser.dir.entries as e (e.path)}
            <li>
              <button type="button" class="entry" data-kind={isDirectory(e) ? 'dir' : 'file'} onclick={() => void browser.choose(e)}
                data-testid="file-browser-entry" data-name={e.name}>
                <svg class="glyph" viewBox="0 0 24 24" aria-hidden="true">
                  {#if isDirectory(e)}
                    <path d="M3 6.5A1.5 1.5 0 0 1 4.5 5h4.6l2 2h8.4A1.5 1.5 0 0 1 21 8.5v9a1.5 1.5 0 0 1-1.5 1.5h-15A1.5 1.5 0 0 1 3 17.5z" />
                  {:else}
                    <path d="M6 3h8l4 4v13a1 1 0 0 1-1 1H6a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1zm8 0v4h4" />
                  {/if}
                </svg>
                <span class="name">{e.name}</span>
                <span class="meta">{entryMeta(e)}</span>
              </button>
            </li>
          {/each}
        </ul>
      {/if}
    </div>
  {/if}
</section>

<style>
  .browser {
    position: fixed;
    inset: 0;
    z-index: 22;
    display: flex;
    flex-direction: column;
    background: var(--surface-base);
    color: var(--text-primary);
    padding-top: env(safe-area-inset-top);
    padding-left: env(safe-area-inset-left);
    padding-right: env(safe-area-inset-right);
  }
  .bar {
    display: flex;
    align-items: center;
    gap: 8px;
    min-height: 52px;
    padding: 4px 8px;
    border-bottom: 1px solid var(--border);
    flex: none;
  }
  .title {
    flex: 1;
    min-width: 0;
    display: flex;
    align-items: center;
    gap: 8px;
    font-weight: 600;
  }
  .title .name {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  /* A long path shows its end, where the folder you are in is. */
  .title.path {
    direction: rtl;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    display: block;
    font-family: var(--font-mono, ui-monospace, 'SF Mono', Menlo, Consolas, monospace);
    font-weight: 500;
    font-size: 13px;
  }
  .dirty {
    font-size: 12px;
    font-weight: 500;
    color: var(--intent-warning, var(--text-muted));
  }
  button {
    font: inherit;
    color: inherit;
  }
  .icon,
  .ghost,
  .primary {
    min-height: 44px;
    min-width: 44px;
    padding: 0 12px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    flex: none;
  }
  .icon {
    font-size: 20px;
    padding: 0;
  }
  .primary {
    background: var(--accent);
    color: var(--text-on-accent, #fff);
    font-weight: 600;
  }
  button:disabled {
    opacity: 0.5;
  }
  .body {
    flex: 1;
    min-height: 0;
    overflow: auto;
    -webkit-overflow-scrolling: touch;
    padding-bottom: env(safe-area-inset-bottom);
  }
  .code-body {
    overflow: hidden;
  }
  .note {
    margin: 0;
    padding: 8px 12px;
    font-size: 13px;
    border-bottom: 1px solid var(--border);
    background: var(--surface-raised);
    flex: none;
  }
  .muted,
  .small {
    color: var(--text-muted);
  }
  .small {
    font-size: 12px;
    margin: 4px 0 0;
  }
  .error {
    color: var(--intent-error);
  }
  .banner {
    margin: 0;
    padding: 10px 12px;
    font-size: 14px;
    border-bottom: 1px solid var(--border);
    flex: none;
  }
  .banner[data-kind='saved'] {
    color: var(--intent-success, var(--text-primary));
  }
  .banner[data-kind='error'] {
    color: var(--intent-error);
  }
  .banner.conflict {
    background: var(--intent-warning-bg, var(--surface-raised));
  }
  .banner.conflict p {
    margin: 0 0 8px;
  }
  .actions {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }
  .entries {
    list-style: none;
    margin: 0;
    padding: 0;
  }
  .entry,
  .draft {
    width: 100%;
    min-height: 52px;
    display: flex;
    align-items: center;
    gap: 12px;
    padding: 6px 14px;
    border: 0;
    border-bottom: 1px solid var(--border);
    background: transparent;
    text-align: left;
  }
  .entry:active,
  .draft:active {
    background: var(--surface-hover, var(--surface-raised));
  }
  .entry .name,
  .draft .name {
    flex: 1;
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .entry .meta,
  .draft .meta {
    flex: none;
    font-size: 12px;
    color: var(--text-muted);
  }
  .draft .meta {
    flex: 0 1 50%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    direction: rtl;
  }
  .glyph {
    width: 22px;
    height: 22px;
    flex: none;
    fill: none;
    stroke: var(--text-muted);
    stroke-width: 1.6;
    stroke-linejoin: round;
  }
  .entry[data-kind='dir'] .glyph {
    stroke: var(--accent);
  }
  .drafts {
    padding: 8px 0 0;
    border-bottom: 1px solid var(--border);
    background: var(--surface-raised);
    flex: none;
    max-height: 30%;
    overflow: auto;
  }
  .drafts > .small {
    padding: 0 14px 4px;
  }
  .empty {
    padding: 24px 16px;
  }
  .empty .actions {
    margin-top: 16px;
  }
  .image-body {
    display: flex;
    align-items: flex-start;
    justify-content: center;
    padding: 12px;
  }
  .image {
    max-width: 100%;
    height: auto;
    image-rendering: auto;
  }
  .sound {
    width: 100%;
  }
  /* A page brings its own colours or none, and none means black on white. */
  .page {
    flex: 1;
    min-height: 0;
    width: 100%;
    border: 0;
    background: #fff;
  }
  .plain {
    margin: 0;
    padding: 8px 12px;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    font-size: 13px;
  }
</style>
