<!-- An entry's details, as the peek card, the menu's header and the columns view all show them. -->
<script lang="ts">
  import { count } from '$lib/utils/formats.svelte';
  import { kindLabel, permOctal, relativeTime, type FileEntry } from './file-entry';
  import { fileName, fileSize, fileDate, filePerms } from './FileSnippets.svelte';
  import FileThumb from './FileThumb.svelte';

  interface Props {
    entry: FileEntry;
    now: number;
    /** Name, kind and one line of facts only — the menu header. */
    compact?: boolean;
    /**
     * Show an image or video entry's picture above the facts, loaded from this session's host.
     * Undefined: no picture (the menu header, and callers that have no session to load from).
     */
    thumbSession?: string | null;
  }

  let { entry, now, compact = false, thumbSession = undefined }: Props = $props();

  const linkTarget = $derived.by(() => {
    const p = entry.obj.properties ?? {};
    const t = p.LinkTarget ?? p.Target ?? p.ResolvedTarget;
    if (Array.isArray(t)) return t.join(', ');
    return typeof t === 'string' ? t : '';
  });
  const octal = $derived(permOctal(entry.perms));
  const when = $derived(relativeTime(entry.mtime, now));
</script>

<div class="fl-details-card" class:compact>
  {#if !compact && thumbSession !== undefined}
    <FileThumb {entry} sessionManagerId={thumbSession} variant="card" />
  {/if}
  <div class="fl-details-name">{@render fileName(entry)}</div>
  <div class="fl-details-kind">{kindLabel(entry)}</div>
  {#if compact}
    <div class="fl-details-line">
      {#if !entry.isDir && entry.sizeNum}{@render fileSize(entry)} ·{' '}{/if}{#if when}<span title={entry.dateFull}>{when}</span>{/if}{#if entry.perms}{' '}· {@render filePerms(entry)}{/if}
    </div>
  {:else}
    <dl class="fl-details">
      {#if !entry.isDir}
        <dt>size</dt>
        <dd>{@render fileSize(entry)}{#if entry.sizeBytes !== null && entry.sizeUnit}{' '}<span class="unit">{count(entry.sizeBytes)} bytes</span>{/if}</dd>
      {/if}
      {#if entry.dateLabel}
        <dt>modified</dt>
        <dd>{@render fileDate(entry)}{#if when && entry.mtime !== null}{' '}<span class="unit">{when === 'now' ? 'just now' : when}</span>{/if}</dd>
      {/if}
      {#if entry.perms}
        <dt>mode</dt>
        <dd>{@render filePerms(entry)}{#if octal}{' '}<span class="unit">{octal}</span>{/if}</dd>
      {/if}
      {#if entry.owner}
        <dt>owner</dt>
        <dd><span class="owner">{entry.owner}</span>{#if entry.group}{' '}<span class="group">{entry.group}</span>{/if}</dd>
      {/if}
      {#if linkTarget}
        <dt>target</dt>
        <dd class="c-link">{linkTarget}</dd>
      {/if}
      <dt>path</dt>
      <dd class="fl-details-path">{entry.fullPath}</dd>
    </dl>
  {/if}
</div>

<style>
  .fl-details-card { min-width: 0; }
  .fl-details-kind { color: var(--fg-muted); font-size: 0.85em; margin: 1px 0 6px; }
  .compact .fl-details-kind { margin-bottom: 2px; }
  .fl-details-line { color: var(--fg-secondary); font-size: 0.85em; }
  .fl-details-path { color: var(--fg-secondary); }
</style>
