<script lang="ts">
  /**
   * An agent's interview round on the phone: the window's own page (`InterviewSurface`), answered through the phone's
   * store. It is loaded when one is shown: the inbox carries neither the page nor its question kinds. A round this build cannot draw, or
   * one that fails to load, is answered on the computer.
   */
  import type { Post, PostSurface } from '$lib/stores/post-model';
  import type { AppSurface, SurfaceAppComponent } from '$lib/components/surfaces/surface-apps';
  import type { ChatAttachments } from '$lib/stores/chat-attachments.svelte';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';

  interface Props {
    store: MobileInboxStore;
    post: Post;
    asked: PostSurface;
    /** The files on this round; null when this phone may not send any. */
    files?: ChatAttachments | null;
  }

  let { store, post, asked, files = null }: Props = $props();

  // What is written is kept under the host, not its route, which every connect mints anew, and under the post: the
  // agent may start another interview under the same name. The post goes along, so an answer names the round it was
  // written for, also when the agent has replaced it since.
  const surface = $derived({
    id: post.id, kind: asked.kind, data: asked.data ?? {}, state: post.answerable ? 'open' : 'closed',
    sessionManagerId: post.hostKey, ownerProcessId: post.from.processId ?? '', post
  });

  let Native = $state.raw<SurfaceAppComponent | null>(null);
  let failed = $state(false);
  $effect(() => {
    let live = true;
    const { kind, data } = surface;
    void (async () => {
      try {
        const app = (await import('$lib/components/surfaces/surface-apps')).nativeAppFor({ kind, data });
        const page = await app?.load();
        if (!live) return;
        if (page) Native = page;
        failed = !page;
      } catch {
        if (live) failed = true;
      }
    })();
    return () => { live = false; };
  });

  const act = async (of: AppSurface, actionId: string, values?: Record<string, unknown>, opts?: { partial?: boolean }): Promise<string | null> => {
    const p = (of as typeof surface).post;
    // The store takes one write per row at a time and says nothing about the second.
    if (store.rowStatus(`post:${p.id}`)?.busy) return 'An answer is still on its way. Try again in a moment.';
    const refused = await store.answer(p, { actionId, ...(values ? { values } : {}), ...(opts?.partial ? { partial: true } : {}) });
    if (refused) return refused;
    // Settled by another device first: the store shows the post as it now stands, and calls that no refusal.
    const got = store.postOf(p.id)?.answer?.values as { sid?: unknown } | null | undefined;
    return got && got.sid !== values?.sid ? 'This round was already answered somewhere else.' : null;
  };
</script>

<div class="interview" data-testid="mobile-interview">
  {#if failed}
    <p class="note">Answer this one on your computer.</p>
  {:else if Native}
    <Native {surface} {act} {files} touch bare />
  {:else}
    <p class="note">Loading…</p>
  {/if}
</div>

<style>
  .interview {
    min-width: 0;
  }

  /* A thumb's size for every control, and 16px: a phone zooms the page into a smaller field. */
  .interview :global(:is(button, summary)) {
    min-height: 44px;
    min-width: 44px;
    touch-action: manipulation;
  }

  .interview :global(:is(textarea, input:not([type='range'], [type='checkbox'], [type='radio']))) {
    min-height: 44px;
    font-size: 16px;
  }

  /* Two lines: at this size a field's hint wraps. */
  .interview :global(textarea) {
    min-height: 68px;
  }

  /* The row scrolls with the inbox, above the phone's tabs: its buttons come after the questions. */
  .interview :global(footer) {
    position: static;
    background: transparent;
  }

  .note {
    margin: 0;
    color: var(--text-muted);
    font-size: 14px;
  }
</style>
