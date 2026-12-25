<!--
  Images, video and audio, drawn by the app's own elements from the backend's loopback file URL
  (it answers Range requests, so a video seeks and a large file streams).

  An image fits the pane by default — a small one is scaled UP to a usable size (pixelated, so an
  icon reads as its pixels, not a blur), which is what made a 16px icon in the old frame look like
  an empty viewer. Click or `0` toggles actual size; `+` / `-` zoom — offered only when zooming
  would change anything (utils/image-zoom.ts): an image shown at its own size gets no zoom UI.
-->
<script lang="ts">
  import { count } from '$lib/utils/formats.svelte';
  import { onMount } from 'svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { baseName } from '$lib/utils/path-display';
  import { isZoomable } from '$lib/utils/image-zoom';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { mediaNote } from './media-note';
  import { handOffMedia, takeMediaHandoff } from './media-handoff';

  interface Props {
    kind: 'image' | 'video' | 'audio';
    filePath: string;
    url: string;
    sizeBytes?: number | null;
    onClose: () => void;
    /** Save the file to this computer (the viewer overlay's; absent where it cannot). */
    onSave?: () => void;
    /** Show it as a panel beside the terminal instead (the overlay's; absent in a panel). */
    onPanel?: () => void;
  }

  let { kind, filePath, url, sizeBytes = null, onClose, onSave, onPanel }: Props = $props();

  /**
   * "Open in panel": the panel's player carries on where this one is (media-handoff.ts) — the same
   * moment, still playing if it was — instead of starting the file over.
   */
  function toPanel() {
    if (mediaEl) handOffMedia(filePath, { time: mediaEl.currentTime, playing: !mediaEl.paused && !mediaEl.ended });
    onPanel?.();
  }

  /** A player opened by "Open in panel" picks up the moment the overlay's was at, once its metadata allows a seek. */
  function resumeHandedOff(el: HTMLMediaElement) {
    const handed = takeMediaHandoff(filePath);
    if (!handed) return;
    if (handed.time > 0) el.currentTime = handed.time;
    if (handed.playing) void el.play()?.catch?.(() => {});
  }

  /** "Copy mm:ss": the file and the moment playing, for a comment the user types beside it. */
  async function copyNote() {
    const note = mediaNote(fileName, mediaEl?.currentTime ?? 0);
    try {
      await navigator.clipboard.writeText(note);
      notificationStore.showToast('Copied', note, 'success');
    } catch {
      notificationStore.showToast('Could not copy', note, 'error');
    }
  }

  const fileName = $derived(baseName(filePath));
  let natural = $state<{ w: number; h: number } | null>(null);
  let failed = $state(false);
  /** 'fit' = contained in the pane; a number = scale factor of the natural size. */
  let zoom = $state<'fit' | number>('fit');
  let stageEl = $state<HTMLDivElement | undefined>(undefined);
  let mediaEl = $state<HTMLVideoElement | HTMLAudioElement | undefined>(undefined);

  const pixelated = $derived(!!natural && Math.max(natural.w, natural.h) <= 128);
  let imgEl = $state<HTMLImageElement | undefined>(undefined);
  /** The size the image is drawn at, kept by a ResizeObserver: the pane resizing or the image loading changes it. */
  let shown = $state<{ w: number; h: number } | null>(null);
  const zoomable = $derived(kind === 'image' && isZoomable({ natural, shown, zoom }));

  function measure() {
    if (!imgEl) return;
    const r = imgEl.getBoundingClientRect();
    shown = r.width > 0 && r.height > 0 ? { w: r.width, h: r.height } : null;
  }

  $effect(() => {
    const el = imgEl;
    if (!el || typeof ResizeObserver === 'undefined') return;
    const ro = new ResizeObserver(() => measure());
    ro.observe(el);
    return () => ro.disconnect();
  });

  function sizeLabel(bytes: number): string {
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${count(bytes / 1024, 1)} KB`;
    return `${count(bytes / (1024 * 1024), 1)} MB`;
  }

  function zoomBy(factor: number) {
    if (!natural) return;
    const current = zoom === 'fit' ? fitScale() : zoom;
    zoom = Math.min(32, Math.max(0.05, current * factor));
  }

  function fitScale(): number {
    if (!natural || !stageEl) return 1;
    const r = stageEl.getBoundingClientRect();
    return Math.min((r.width - 32) / natural.w, (r.height - 32) / natural.h);
  }

  function onStageKey(ev: KeyboardEvent) {
    if (kind !== 'image' || !zoomable) return;
    if (ev.key === '+' || ev.key === '=') zoomBy(1.25);
    else if (ev.key === '-' || ev.key === '_') zoomBy(0.8);
    else if (ev.key === '0') zoom = zoom === 'fit' ? 1 : 'fit';
    else return;
    ev.preventDefault();
  }

  onMount(() => {
    // The user opened it: into the media (center-focus claimOpen). Restored or agent-opened: not.
    requestAnimationFrame(() => {
      const target = mediaEl ?? stageEl;
      if (target && centerFocus.claimOpen(target, 'viewer')) target.focus({ preventScroll: true });
    });
    return () => { mediaEl?.pause?.(); };
  });
</script>

<div class="media-viewer" data-testid="media-viewer" data-kind={kind}>
  <div class="viewer-header">
    <span class="file-name" title={filePath}>{fileName}</span>
    <span class="meta">
      {#if natural}{natural.w} × {natural.h}{/if}{#if natural && sizeBytes !== null}{' '}·{' '}{/if}{#if sizeBytes !== null}{sizeLabel(sizeBytes)}{/if}{#if kind === 'image' && natural}{' '}· {zoom === 'fit' ? 'fit' : `${Math.round(zoom * 100)}%`}{/if}
    </span>
    <span class="spacer"></span>
    {#if zoomable}
      <button type="button" class="hdr-btn" data-testid="image-zoom-out" title="Zoom out (-)" onclick={() => zoomBy(0.8)}>−</button>
      <button type="button" class="hdr-btn" data-testid="image-zoom-in" title="Zoom in (+)" onclick={() => zoomBy(1.25)}>+</button>
      <button type="button" class="hdr-btn" data-testid="image-zoom-toggle" aria-pressed={zoom !== 'fit'} title="Fit / actual size (0)"
        onclick={() => (zoom = zoom === 'fit' ? 1 : 'fit')}>{zoom === 'fit' ? '1:1' : 'Fit'}</button>
    {/if}
    {#if kind !== 'image'}
      <button type="button" class="hdr-btn" data-testid="media-copy-time" title="Copy the file name and the time playing now, to paste into a comment" onclick={copyNote}>Copy time</button>
    {/if}
    {#if onPanel}<button type="button" class="hdr-btn" data-testid="viewer-to-panel" title="Show it beside the terminal instead, so you can type while it plays" onclick={toPanel}>Open in panel</button>{/if}
    {#if onSave}<button type="button" class="hdr-btn" data-testid="viewer-save" title="Save a copy of this file to this computer's Downloads folder" onclick={onSave}>Save to computer</button>{/if}
    <button data-panel-close type="button" class="hdr-btn" title="Close (Esc)" onclick={onClose}>Close</button>
  </div>

  <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
  <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
  <div class="stage" class:checker={kind === 'image'} class:scroll={zoom !== 'fit'} bind:this={stageEl}
    tabindex="0" role="figure" aria-label={fileName} onkeydown={onStageKey}>
    {#if failed}
      <div class="state error" role="alert">Could not load {fileName}.</div>
    {:else if kind === 'image'}
      <!-- svelte-ignore a11y_click_events_have_key_events -->
      <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
      <img
        bind:this={imgEl}
        src={url}
        alt={fileName}
        class:fit={zoom === 'fit'}
        class:zoomable
        class:pixelated
        style:width={zoom === 'fit' || !natural ? undefined : `${natural.w * zoom}px`}
        style:height={zoom === 'fit' || !natural ? undefined : `${natural.h * zoom}px`}
        style:--min-fit={natural && pixelated ? `${Math.min(natural.w * 16, 512)}px` : undefined}
        onload={(e) => { const i = e.currentTarget as HTMLImageElement; natural = { w: i.naturalWidth, h: i.naturalHeight }; measure(); }}
        onerror={() => (failed = true)}
        onclick={() => { if (zoomable) zoom = zoom === 'fit' ? 1 : 'fit'; }}
      />
    {:else if kind === 'video'}
      <!-- svelte-ignore a11y_media_has_caption -->
      <video bind:this={mediaEl} src={url} controls preload="metadata"
        onloadedmetadata={(e) => { const v = e.currentTarget as HTMLVideoElement; natural = { w: v.videoWidth, h: v.videoHeight }; resumeHandedOff(v); }}
        onerror={() => (failed = true)}></video>
    {:else}
      <div class="audio-card">
        <div class="audio-icon" aria-hidden="true">♪</div>
        <div class="audio-name">{fileName}</div>
        <audio bind:this={mediaEl} src={url} controls preload="metadata"
          onloadedmetadata={(e) => resumeHandedOff(e.currentTarget as HTMLAudioElement)} onerror={() => (failed = true)}></audio>
      </div>
    {/if}
  </div>
</div>

<style>
  .media-viewer { display: flex; flex-direction: column; flex: 1; min-height: 0; }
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
    padding: 4px 10px; border: 1px solid var(--border-color); border-radius: 4px; min-width: 2.2em;
    font: inherit; font-size: 0.85em; cursor: pointer;
    background: var(--bg-secondary); color: var(--fg-secondary);
  }
  .hdr-btn:hover:not(:disabled) { background: var(--bg-hover); color: var(--fg-primary); }
  .hdr-btn:disabled { opacity: 0.5; cursor: default; }
  .stage {
    flex: 1; min-height: 0; display: flex; align-items: center; justify-content: center;
    overflow: hidden; outline: none; background: var(--bg-primary);
  }
  .stage.scroll { overflow: auto; align-items: safe center; justify-content: safe center; }
  .stage:focus-visible { box-shadow: inset 0 0 0 2px color-mix(in srgb, var(--accent) 50%, transparent); }
  .checker {
    background-color: var(--bg-secondary);
    background-image:
      linear-gradient(45deg, var(--bg-tertiary) 25%, transparent 25%),
      linear-gradient(-45deg, var(--bg-tertiary) 25%, transparent 25%),
      linear-gradient(45deg, transparent 75%, var(--bg-tertiary) 75%),
      linear-gradient(-45deg, transparent 75%, var(--bg-tertiary) 75%);
    background-size: 16px 16px;
    background-position: 0 0, 0 8px, 8px -8px, -8px 0;
  }
  img { display: block; cursor: default; box-shadow: 0 2px 12px var(--scrim-overlay); flex: none; }
  img.fit {
    max-width: calc(100% - 32px); max-height: calc(100% - 32px); object-fit: contain;
    /* A tiny image is scaled up toward a readable size; max-* still keeps it inside the pane. */
    min-width: min(var(--min-fit, 0px), calc(100% - 32px));
  }
  img.fit.zoomable { cursor: zoom-in; }
  img:not(.fit) { cursor: zoom-out; max-width: none; max-height: none; }
  img.pixelated { image-rendering: pixelated; }
  video { max-width: 100%; max-height: 100%; background: #000; outline: none; }
  .audio-card { display: flex; flex-direction: column; align-items: center; gap: 12px; color: var(--fg-secondary); }
  .audio-icon { font-size: calc(64 * var(--px)); color: var(--accent); }
  .audio-name { font-family: var(--font-mono); }
  .state.error { color: var(--intent-error); font-family: var(--font-mono); }
</style>
