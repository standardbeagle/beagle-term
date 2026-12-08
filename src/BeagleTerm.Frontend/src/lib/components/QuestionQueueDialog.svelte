<script lang="ts">
  /**
   * The questions queue: every question waiting on the user, from every terminal and host, one at a
   * time, oldest first ("2 of 5", ‹ ›). Opened from the pill (`QuestionsPill`); mounted once by the
   * app shell at the overlay layer, like the interview popup it looks like.
   *
   * Each question is drawn by the renderer its source already has, and answered through it — so
   * the answer goes back exactly as it would from anywhere else:
   *   - a post (an option question, a reply, an interview round, a form): `PostCard`, in place;
   *   - a surface from a host that predates posts: `SurfaceCard`;
   *   - a credential / replace question: its dialog ("Show dialog");
   *   - a terminal or agent at a prompt (a permission, an AskUserQuestion): where it is ("Go to").
   * Answering one takes it out of the list and the next takes its place; the queue closes itself
   * when none is left. Esc, × and the backdrop are "not now": nothing is sent, the questions stay.
   */
  import { onMount, tick } from 'svelte';
  import { questionsStore } from '$lib/stores/questions.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { railStore } from '$lib/stores/rail.svelte';
  import { performInboxAct, actGoes } from '$lib/utils/inbox-open';
  import { focusTrap } from '$lib/utils/focus-trap';
  import type { InboxAct } from '$lib/utils/inbox-items';
  import PostCard from './posts/PostCard.svelte';
  import SurfaceCard from './surfaces/SurfaceCard.svelte';
  import { actLabel } from './rail/InboxLens.svelte';

  interface Props {
    /** Brings the work forward after a Go to (the shell's focusWork). */
    onFocusWork?: () => void;
  }

  let { onFocusWork }: Props = $props();

  const questions = questionsStore();
  const overlayManager = getOverlayManager();
  const current = $derived(questions.current);
  const count = $derived(questions.count);

  let dialogEl = $state<HTMLElement | null>(null);
  let error = $state<string | null>(null);
  let opener: HTMLElement | null = null;

  function close() {
    questions.close();
  }

  function run(act: InboxAct | null) {
    if (!act) return;
    // Going to the question is leaving the queue for it.
    close();
    performInboxAct(act, {
      chats: overlayManager,
      focusWork: onFocusWork,
      stay: !actGoes(act),
      say: (t) => railStore.say(t),
      notice: (t) => railStore.notice(t)
    });
  }

  onMount(() => {
    opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    function onKey(event: KeyboardEvent) {
      if (event.defaultPrevented) return;
      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        close();
      }
    }
    window.addEventListener('keydown', onKey, { capture: true });
    void tick().then(() => {
      if (dialogEl) centerFocus.claimDialog(dialogEl.querySelector<HTMLElement>('.qq-body button:not([disabled]), .qq-body input, .qq-body textarea') ?? dialogEl);
    });
    return () => {
      window.removeEventListener('keydown', onKey, { capture: true });
      if (dialogEl) centerFocus.releaseDialog(dialogEl);
      if (opener?.isConnected) opener.focus();
    };
  });
</script>

{#if current}
  <!-- svelte-ignore a11y_click_events_have_key_events -->
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class="qq-backdrop" data-testid="question-queue-backdrop"
    onclick={(e) => { if (e.target === e.currentTarget) close(); }}>
    <div class="qq" role="dialog" aria-modal="true" aria-labelledby="qq-title" tabindex="-1"
      data-testid="question-queue" data-question-kind={current.kind}
      bind:this={dialogEl} use:focusTrap>
      <header>
        <h2 id="qq-title">Questions</h2>
        <span class="pos" data-testid="question-queue-position">{questions.index + 1} of {count}</span>
        {#if count > 1}
          <button type="button" class="nav" aria-label="Previous question" onclick={() => questions.step(-1)}>&#x2039;</button>
          <button type="button" class="nav" aria-label="Next question" onclick={() => questions.step(1)}>&#x203A;</button>
        {/if}
        <span class="spacer"></span>
        <button type="button" class="close" data-testid="question-queue-close" onclick={close}
          aria-label="Close (the questions stay)" title="Close (Esc): the questions stay, answer later">&#x2715;</button>
      </header>
      <div class="who">
        <span class="t">{current.title}</span>
        {#if current.asker}<span class="asker">{current.asker}</span>{/if}
        {#if current.where}<span class="where">{current.where}</span>{/if}
      </div>
      <div class="qq-body">
        {#key current.key}
          {#if current.kind === 'post'}
            <PostCard post={current.post} onError={(m) => { error = m; }} />
          {:else if current.kind === 'surface'}
            <SurfaceCard surface={current.surface} bare />
          {:else}
            {@const act = current.entry.act ?? current.entry.open}
            <div class="elsewhere">
              {#if current.entry.status}<p>{current.entry.status}</p>{/if}
              <p class="hint">
                {current.kind === 'request'
                  ? 'Answered in its dialog.'
                  : 'Answered where it is asked.'}
              </p>
              {#if act}
                <button type="button" class="go" data-testid="question-queue-go" onclick={() => run(act)}>{actLabel(act)}</button>
              {/if}
            </div>
          {/if}
        {/key}
      </div>
      {#if error}<div class="error" role="alert">{error}</div>{/if}
    </div>
  </div>
{/if}

<style>
  .qq-backdrop {
    position: fixed;
    inset: 0;
    z-index: 1000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }
  .qq {
    display: flex;
    flex-direction: column;
    width: min(880px, 94vw);
    max-height: 90vh;
    background-color: var(--surface-raised, var(--bg-primary));
    border: 1px solid var(--border);
    border-radius: 8px;
    box-shadow: 0 8px 32px var(--scrim-overlay);
    color: var(--fg-primary);
    overflow: hidden;
  }
  .qq:focus {
    outline: none;
  }
  header {
    flex: 0 0 auto;
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 10px 14px;
    border-bottom: 1px solid var(--border-color);
  }
  h2 {
    margin: 0;
    font-size: 1em;
    font-weight: 600;
  }
  .pos {
    color: var(--fg-muted);
    font-size: 12px;
    font-variant-numeric: tabular-nums;
  }
  .spacer {
    flex: 1;
  }
  .who {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 8px;
    padding: 8px 14px 0;
  }
  .who .t {
    font-weight: 600;
  }
  .asker,
  .where {
    color: var(--fg-muted);
    font-size: 11px;
  }
  .asker {
    font-family: var(--font-mono);
  }
  .qq-body {
    flex: 1 1 auto;
    min-height: 0;
    overflow: auto;
    padding: 10px 14px 12px;
  }
  .elsewhere p {
    margin: 0 0 8px;
  }
  .hint {
    color: var(--fg-muted);
  }
  button {
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    padding: 3px 10px;
    font: inherit;
    font-size: 12px;
    cursor: pointer;
  }
  button:hover {
    background: var(--bg-hover);
  }
  .nav {
    padding: 0 8px;
    font-size: 14px;
  }
  .close {
    border: none;
    background: none;
    padding: 2px 6px;
    color: var(--fg-muted);
    font-size: 14px;
  }
  .error {
    padding: 4px 14px 8px;
    color: var(--accent-red, #d66);
    font-size: 12px;
  }
</style>
