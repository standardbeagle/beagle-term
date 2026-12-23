<script lang="ts">
  /**
   * A Program Edit diff offer, opened (docs/protocols/program-edit.md, `edit.open` with `view: diff`): the other side
   * (an `against` path, or the file at a Git revision) against the file, both read by the host's daemon when the user
   * opened it, never before. Report-only: nothing here writes either file. The line diff is the editor's own
   * (`diffLines`, the Compare view's), drawn the same way.
   */
  import { onMount } from 'svelte';
  import { posts, type Post } from '$lib/stores/posts.svelte';
  import { diffLines } from '$lib/utils/editor-file';
  import type { RoundDiff } from '$lib/utils/post-round';

  interface Props {
    post: Post;
    onClose: () => void;
    /** Opens the file itself (the viewer at the offer's line), when the card can. */
    onOpenFile?: () => void;
  }

  let { post, onClose, onOpenFile }: Props = $props();

  let diff = $state<RoundDiff | null>(null);
  let error = $state<string | null>(null);
  let dialog: HTMLDivElement;

  const lines = $derived(diff ? diffLines(diff.left.content ?? '', diff.right.content) : null);
  const counts = $derived(lines
    ? { removed: lines.filter((l) => l.kind === 'disk').length, added: lines.filter((l) => l.kind === 'draft').length }
    : null);

  onMount(() => {
    let alive = true;
    void posts.roundDiff(post).then((got) => {
      if (!alive) return;
      if (got.ok) diff = got.diff;
      else error = got.error;
    });
    dialog?.focus();
    return () => { alive = false; };
  });

  function onKey(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.stopPropagation();
      onClose();
    }
  }
</script>

<!-- svelte-ignore a11y_click_events_have_key_events a11y_no_static_element_interactions a11y_no_noninteractive_element_interactions -->
<div class="backdrop" role="presentation" onclick={onClose}>
  <!-- svelte-ignore a11y_click_events_have_key_events a11y_no_noninteractive_element_interactions -->
  <div class="dialog" role="dialog" aria-modal="true" aria-label="Diff" tabindex="-1" bind:this={dialog}
    data-testid="post-round-diff" onclick={(e) => e.stopPropagation()} onkeydown={onKey}>
    <header>
      <div class="titles">
        <strong>{post.title}</strong>
        {#if diff}
          <span class="sides" data-testid="post-round-diff-sides">
            <span class="side old" title={diff.left.label}>{diff.left.label}</span>
            <span aria-hidden="true">→</span>
            <span class="side new" title={diff.right.label}>{diff.right.label}</span>
          </span>
        {/if}
      </div>
      {#if counts}<span class="counts"><span class="old">−{counts.removed}</span> <span class="new">+{counts.added}</span></span>{/if}
      {#if onOpenFile}<button type="button" class="link" onclick={() => { onOpenFile?.(); onClose(); }}>Open file</button>{/if}
      <button data-panel-close type="button" class="close" aria-label="Close" data-testid="post-round-diff-close" onclick={onClose}>×</button>
    </header>
    {#if error}
      <p class="error" role="alert" data-testid="post-round-diff-error">{error}</p>
    {:else if !diff}
      <p class="muted" role="status">Reading both sides…</p>
    {:else}
      {#if diff.left.content === null}
        <p class="muted note">The file is not in {diff.left.label}: every line is new.</p>
      {/if}
      {#if lines}
        {#if counts && counts.added + counts.removed === 0}
          <p class="muted note" data-testid="post-round-diff-same">No differences.</p>
        {/if}
        <pre class="body" data-testid="post-round-diff-body">{#each lines as line, index (index)}<span class="line diff-{line.kind}">{line.kind === 'disk' ? '− ' : line.kind === 'draft' ? '+ ' : '  '}{line.text}
</span>{/each}</pre>
      {:else}
        <p class="muted note">Too many changed lines to compare here; showing the file.</p>
        <pre class="body">{diff.right.content}</pre>
      {/if}
    {/if}
  </div>
</div>

<style>
  .backdrop { position: fixed; inset: 0; z-index: 1000; display: flex; align-items: center; justify-content: center;
    background: color-mix(in srgb, var(--bg-primary, #000) 55%, transparent); }
  .dialog { width: min(1000px, 92vw); max-height: 86vh; display: flex; flex-direction: column; background: var(--bg-secondary, var(--bg-primary));
    border: 1px solid var(--border); border-radius: 6px; outline: none; overflow: hidden; }
  header { display: flex; align-items: center; gap: 0.75rem; padding: 0.5rem 0.75rem; border-bottom: 1px solid var(--border); }
  .titles { display: flex; flex-direction: column; min-width: 0; flex: 1; }
  .sides { display: flex; gap: 0.4rem; font-size: 0.85em; opacity: 0.85; min-width: 0; }
  .side { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .old { color: var(--accent-red); }
  .new { color: var(--accent-green); }
  .counts { font-size: 0.85em; white-space: nowrap; }
  .close, .link { background: transparent; border: none; color: inherit; cursor: pointer; }
  .close { font-size: 1.25rem; line-height: 1; }
  .link { text-decoration: underline; }
  .body { margin: 0; padding: 0.5rem 0.75rem; overflow: auto; font-size: calc(13 * var(--px)); white-space: pre-wrap; word-break: break-all; }
  .diff-disk { color: var(--accent-red); background-color: color-mix(in srgb, var(--accent-red) 10%, transparent); }
  .diff-draft { color: var(--accent-green); background-color: color-mix(in srgb, var(--accent-green) 10%, transparent); }
  .diff-same { color: var(--fg-muted); }
  .note, .error, .muted { margin: 0.5rem 0.75rem; }
  .muted { opacity: 0.75; }
  .error { color: var(--accent-red); }
</style>
