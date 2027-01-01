<!--
  An image or video entry's picture, from the session's host (see file-thumbnails.ts). Renders
  `fallback` — the entry's usual icon — until the picture has loaded, and keeps it when the entry
  has no thumbnail or the load fails, so a broken image never shows.
-->
<script lang="ts">
  import { untrack, type Snippet } from 'svelte';
  import { forgetThumbnailBase, thumbnailKind, thumbnailUrl, type ThumbnailFile } from './file-thumbnails';

  interface Props {
    entry: ThumbnailFile;
    sessionManagerId?: string | null;
    /** card: the peek card's banner; tile / grid: a listing cell; message: a file attached to a chat message. */
    variant?: 'card' | 'tile' | 'grid' | 'message';
    fallback?: Snippet;
  }

  let { entry, sessionManagerId = null, variant = 'tile', fallback }: Props = $props();

  const kind = $derived(thumbnailKind(entry));
  let url = $state<string | null>(null);
  let loaded = $state(false);
  let failed = $state(false);
  let natural = $state<{ w: number; h: number } | null>(null);

  // The entry object is rebuilt whenever the listing re-derives (its clock ticks): load again only
  // when the FILE or its host changes, or every tile would flicker once a minute.
  const loadKey = $derived(`${kind ?? ''}|${sessionManagerId ?? ''}|${entry.fullPath}`);

  $effect(() => {
    void loadKey;
    const e = untrack(() => entry);
    const sm = untrack(() => sessionManagerId);
    url = null;
    loaded = false;
    failed = false;
    natural = null;
    if (!thumbnailKind(e)) return;
    let cancelled = false;
    void thumbnailUrl(e, sm).then((u) => { if (!cancelled) url = u; });
    return () => { cancelled = true; };
  });

  function onError() {
    failed = true;
    forgetThumbnailBase(sessionManagerId);
  }
</script>

{#if kind && url && !failed}
  <span class="fl-thumb fl-thumb-{variant}" class:loaded data-thumb={kind}>
    {#if kind === 'image'}
      <img
        src={url}
        alt=""
        loading="lazy"
        decoding="async"
        draggable="false"
        class:pixelated={natural !== null && Math.max(natural.w, natural.h) <= 64}
        onload={(ev) => { const i = ev.currentTarget as HTMLImageElement; natural = { w: i.naturalWidth, h: i.naturalHeight }; loaded = true; }}
        onerror={onError}
      />
    {:else}
      <!-- `#t=0.1`: the first frame that is usually not black. Metadata only until then. -->
      <video
        src="{url}#t=0.1"
        muted
        playsinline
        preload="metadata"
        tabindex="-1"
        onloadeddata={(ev) => { const v = ev.currentTarget as HTMLVideoElement; natural = { w: v.videoWidth, h: v.videoHeight }; loaded = true; }}
        onerror={onError}
      ></video>
      <span class="fl-thumb-play" aria-hidden="true">▶</span>
    {/if}
    {#if variant === 'card' && natural}
      <span class="fl-thumb-dims">{natural.w} × {natural.h}</span>
    {/if}
    {#if !loaded && fallback}<span class="fl-thumb-fallback">{@render fallback()}</span>{/if}
  </span>
{:else if fallback}
  {@render fallback()}
{/if}

<style>
  .fl-thumb {
    position: relative; display: inline-flex; align-items: center; justify-content: center;
    overflow: hidden; border-radius: 4px; flex: none;
    background-color: var(--bg-secondary);
    background-image:
      linear-gradient(45deg, var(--bg-tertiary) 25%, transparent 25%),
      linear-gradient(-45deg, var(--bg-tertiary) 25%, transparent 25%),
      linear-gradient(45deg, transparent 75%, var(--bg-tertiary) 75%),
      linear-gradient(-45deg, transparent 75%, var(--bg-tertiary) 75%);
    background-size: 10px 10px;
    background-position: 0 0, 0 5px, 5px -5px, -5px 0;
  }
  .fl-thumb img, .fl-thumb video {
    display: block; width: 100%; height: 100%; object-fit: contain; opacity: 0; transition: opacity 0.12s;
  }
  .fl-thumb.loaded img, .fl-thumb.loaded video { opacity: 1; }
  .fl-thumb img.pixelated { image-rendering: pixelated; }
  .fl-thumb-fallback { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; }
  .fl-thumb-card { width: 100%; height: 160px; margin-bottom: 6px; }
  .fl-thumb-tile { width: 100%; height: 100%; }
  .fl-thumb-message { width: 160px; max-width: 100%; height: 100px; }
  .fl-thumb-grid { width: 1.4em; height: 1.4em; border-radius: 2px; background-size: 6px 6px; }
  .fl-thumb-grid img, .fl-thumb-grid video { object-fit: cover; }
  .fl-thumb-play {
    position: absolute; right: 4px; bottom: 4px; font-size: calc(10 * var(--px)); line-height: 1;
    padding: 2px 4px; border-radius: 3px; color: #fff; background: rgb(0 0 0 / 0.55);
  }
  .fl-thumb-grid .fl-thumb-play { display: none; }
  .fl-thumb-dims {
    position: absolute; left: 4px; bottom: 4px; font-size: calc(10 * var(--px)); padding: 1px 4px; border-radius: 3px;
    color: #fff; background: rgb(0 0 0 / 0.55); font-family: var(--font-mono);
  }
</style>
