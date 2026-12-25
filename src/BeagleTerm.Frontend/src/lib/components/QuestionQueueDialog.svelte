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
   *   - a terminal or agent at a prompt (a permission, an AskUserQuestion): where it is ("Go to");
   *   - what only a daemon lists (a question in a plan, an outage): one button to where it is dealt with.
   * Answering or dismissing one takes it out of the list and the next active one opens in its place
   * (`questions.svelte.ts` → `nextActiveQuestion`), with focus on its first option. Skip (Alt+S) moves
   * the one on screen to the back of this round without answering it — nothing is sent, nothing is
   * marked read — and once only skipped ones are left the round comes back to them. When none is left
   * the queue says "All caught up" and closes itself. Esc, × and the backdrop are "not now": nothing
   * is sent, the questions stay.
   */
  import { onMount, tick, untrack } from 'svelte';
  import { questionsStore } from '$lib/stores/questions.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { railStore } from '$lib/stores/rail.svelte';
  import { performInboxAct, actGoes } from '$lib/utils/inbox-open';
  import { attentionAct, attentionWords } from '$lib/utils/plan-overview';
  import type { PlanAttentionItem } from '$lib/utils/project-plan';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { openPlanItem } from '$lib/stores/plan-item-open';
  import { openAttention } from '$lib/stores/plan-open';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { matchPanelKey, isTextField, isOption, optionsIn, pickOptionN, moveOption, confirmQuestion, PANEL_BINDINGS } from '$lib/utils/panel-keys';
  import type { InboxAct } from '$lib/utils/inbox-items';
  import { actsOnQuestion, askedAs, createQuestionHold, surfaceAskedAs } from '$lib/utils/question-hold.svelte';
  import QuestionChanged from './QuestionChanged.svelte';
  import PostCard from './posts/PostCard.svelte';
  import SurfaceCard from './surfaces/SurfaceCard.svelte';
  import { actLabel } from './rail/InboxLens.svelte';

  interface Props {
    /** Brings the work forward after a Go to (the shell's focusWork). */
    onFocusWork?: (opts?: { executionId?: string }) => void;
  }

  let { onFocusWork }: Props = $props();

  const questions = questionsStore();
  const overlayManager = getOverlayManager();
  const current = $derived(questions.current);
  const count = $derived(questions.count);
  const caughtUp = $derived(questions.caughtUp);
  const skippedHere = $derived(questions.skippedCount);
  const isSkipped = $derived(current ? questions.isSkipped(current.key) : false);

  /** How long "All caught up" stays before the queue closes itself. */
  const CAUGHT_UP_MS = 2500;

  let dialogEl = $state<HTMLElement | null>(null);
  let error = $state<string | null>(null);
  let opener: HTMLElement | null = null;

  function close() {
    questions.close();
  }

  function skip() {
    error = null;
    questions.skip();
    announcement = `Skipped. ${count} waiting`;
  }

  /** Where focus goes in a question, first match wins: its options, then any answer control. */
  const FIRST_CONTROL = [
    '.qq-body [data-testid="post-question"] :is(button, input, textarea):not([disabled])',
    '.qq-body :is(input, textarea):not([disabled])',
    '.qq-body button:not([disabled]):not(.link)',
    '[data-testid="question-queue-done"]'
  ];

  /** Into the question on screen: its first option, else its first control, else the dialog. */
  function focusFirst() {
    if (!dialogEl) return;
    const first = FIRST_CONTROL.map((sel) => dialogEl!.querySelector<HTMLElement>(sel)).find((el) => !!el);
    (first ?? dialogEl).focus();
  }

  // The question went by itself, and the user may be pressing on it still.
  const hold = createQuestionHold();
  $effect(() => {
    const now = current ? { key: current.key, as: current.kind === 'post' ? askedAs(current.post) : current.kind === 'surface' ? surfaceAskedAs(current.surface) : current.key } : null;
    const waiting = questions.items;
    untrack(() => hold.shows(now, (key) => waiting.some((q) => q.key === key)));
  });

  // A new question on screen (the next one after an answer, a dismissal or a skip): focus goes to its
  // first option, so the keyboard carries on. The first one is placed as the dialog opens, below.
  let shownKey: string | null | undefined;
  $effect(() => {
    const key = caughtUp ? '\u0000caught-up' : current?.key ?? null;
    if (shownKey === undefined) {
      shownKey = key;
      return;
    }
    if (key === shownKey) return;
    shownKey = key;
    error = null;
    void tick().then(focusFirst);
  });

  // Nothing left: say so, briefly, then go.
  $effect(() => {
    if (!caughtUp) return;
    const t = setTimeout(close, CAUGHT_UP_MS);
    return () => clearTimeout(t);
  });

  /** What the screen reader hears after the queue moves on ("Answered, 2 left", "All caught up"). */
  let announcement = $state('');
  let helpOpen = $state(false);
  let lastCount = count;
  $effect(() => {
    const n = count;
    const was = lastCount;
    lastCount = n;
    if (n === 0 && was > 0) announcement = 'All caught up';
    else if (n < was) announcement = `Answered, ${n} left`;
  });

  function body(): HTMLElement | null {
    return dialogEl?.querySelector<HTMLElement>('.qq-body') ?? null;
  }

  /** The panel keys (`utils/panel-keys.ts`). Returns whether the key was the queue's. */
  function handleKey(event: KeyboardEvent, active: Element | null): boolean {
    const root = body();
    if (caughtUp) {
      if (event.key === 'Escape' || event.key === 'Enter') {
        close();
        return true;
      }
      return false;
    }
    if (!current || !root) return false;
    const action = matchPanelKey(event, {
      kind: 'question',
      inText: isTextField(active),
      onOption: isOption(root, active)
    });
    if (!action) return false;
    if (actsOnQuestion(action.type) && hold.blocks(event)) return true;
    const multiple = current.kind === 'post' && !!current.post.question?.multiple;
    switch (action.type) {
      case 'close':
        if (helpOpen) helpOpen = false;
        else close();
        return true;
      case 'skip':
        skip();
        return true;
      case 'next':
        questions.step(1);
        return true;
      case 'prev':
        questions.step(-1);
        return true;
      case 'first':
        questions.goTo(0);
        return true;
      case 'last':
        questions.goTo(count - 1);
        return true;
      case 'pick':
        return pickOptionN(root, action.n, multiple);
      case 'option-next':
        moveOption(root, active, 1);
        return true;
      case 'option-prev':
        moveOption(root, active, -1);
        return true;
      case 'help':
        helpOpen = !helpOpen;
        return true;
      case 'submit-text': {
        const send = root.querySelector<HTMLElement>('[data-testid="post-send"]');
        if (!send || (send as HTMLButtonElement).disabled) return false;
        send.click();
        return true;
      }
      case 'confirm': {
        // Enter on a button that is not an option is that button's own (Send, Dismiss, Go to).
        if (active instanceof HTMLButtonElement && !isOption(root, active)) return false;
        if (current.kind !== 'post') {
          const go = root.querySelector<HTMLElement>('[data-testid="question-queue-go"], button:not([disabled])');
          go?.click();
          return !!go;
        }
        const recommended = optionsIn(root).find((o) => o.querySelector('.rec')) ?? null;
        return confirmQuestion(root, active, root.querySelector<HTMLElement>('[data-testid="post-send"]'), { multiple, recommended })
          || isOption(root, active);
      }
      default:
        return false;
    }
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

  /** Leaves the queue only once there is something to go to. */
  async function openListed(item: PlanAttentionItem) {
    const why = attentionAct(item).act === 'item' ? openPlanItem(item) : await openAttention(item);
    if (why) error = why;
    else close();
  }

  onMount(() => {
    opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    function onKey(event: KeyboardEvent) {
      if (event.defaultPrevented || !dialogEl) return;
      const active = document.activeElement;
      // The queue is modal: its keys while focus is in it (or nowhere yet), never anywhere else.
      if (active && active !== document.body && !dialogEl.contains(active)) return;
      if (handleKey(event, active)) {
        event.preventDefault();
        event.stopPropagation();
      }
    }
    window.addEventListener('keydown', onKey, { capture: true });
    // Only the user opens it (the pill, its shortcut, the leader), so it takes the keyboard at once. It used to wait for
    // the user to stop typing, as a dialog nobody asked for does: opened from a focused terminal it never got the keys,
    // and an answer was typed into the program behind it.
    void tick().then(focusFirst);
    return () => {
      window.removeEventListener('keydown', onKey, { capture: true });
      if (dialogEl) centerFocus.releaseDialog(dialogEl);
      if (opener?.isConnected) opener.focus();
    };
  });
</script>

{#if current || caughtUp}
  <!-- svelte-ignore a11y_click_events_have_key_events -->
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class="qq-backdrop" data-testid="question-queue-backdrop"
    onclick={(e) => { if (e.target === e.currentTarget) close(); }}>
    <div class="qq" role="dialog" aria-modal="true" aria-labelledby="qq-title" tabindex="-1"
      data-testid="question-queue" data-question-kind={current?.kind ?? 'none'} data-question-key={current?.key ?? ''}
      bind:this={dialogEl} use:focusTrap>
      <header>
        <h2 id="qq-title">Questions</h2>
        {#if current}
          <span class="pos" data-testid="question-queue-position">{questions.index + 1} of {count}</span>
        {/if}
        {#if skippedHere > 0 && current}
          <span class="skipped" data-testid="question-queue-skipped"
            title="Skipped this round: still waiting, shown again after the others">{skippedHere} skipped</span>
        {/if}
        {#if current && isSkipped}<span class="again" data-testid="question-queue-again">Skipped earlier</span>{/if}
        {#if current && count > 1}
          <button type="button" class="nav" aria-label="Previous question" aria-keyshortcuts="K ArrowLeft"
            title="Previous question (K)" data-testid="question-queue-prev" onclick={() => questions.step(-1)}>&#x2039;</button>
          <button type="button" class="nav" aria-label="Next question" aria-keyshortcuts="J ArrowRight"
            title="Next question (J)" data-testid="question-queue-next" onclick={() => questions.step(1)}>&#x203A;</button>
        {/if}
        <span class="spacer"></span>
        <button type="button" class="help" data-testid="question-queue-help" aria-expanded={helpOpen}
          aria-keyshortcuts="?" aria-label="Keyboard keys" title="Keyboard keys (?)" onclick={() => (helpOpen = !helpOpen)}>?</button>
        <button data-panel-close type="button" class="close" data-testid="question-queue-close" onclick={close}
          aria-label="Close (the questions stay)" aria-keyshortcuts="Escape" title="Close (Esc): the questions stay, answer later">&#x2715;</button>
      </header>
      {#if helpOpen}
        <div class="keys" role="note" aria-label="Keyboard keys" data-testid="question-queue-keys">
          <dl>
            {#each PANEL_BINDINGS as b (b.keys)}
              <dt><kbd>{b.keys}</kbd></dt><dd>{b.description}</dd>
            {/each}
          </dl>
        </div>
      {/if}
      <p class="sr-only" role="status" aria-live="polite" data-testid="question-queue-announce">{announcement}</p>
      {#if !current}
        <div class="caught-up" role="status" data-testid="question-queue-caught-up">
          <p class="done-line"><span class="tick" aria-hidden="true">&#x2713;</span> All caught up</p>
          <p class="hint">Nothing else is waiting on you.</p>
          <button type="button" data-testid="question-queue-done" onclick={close}>Close <kbd>Esc</kbd></button>
        </div>
      {:else}
      <!-- A post's card says who asks and what, itself; this line is for the questions that are not posts. -->
      {#if current.kind !== 'post'}
        <div class="who" data-testid="question-queue-who">
          <span class="t">{current.title}</span>
          {#if current.asker}<span class="asker">{current.asker}</span>{/if}
          {#if current.where}<span class="where">{current.where}</span>{/if}
        </div>
      {/if}
      <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
      <div class="qq-body" class:post={current.kind === 'post'} onclickcapture={hold.stopClick}>
        {#key current.key}
          <div class="qq-question">
          {#if current.kind === 'post'}
            <PostCard post={current.post} onError={(m) => { error = m; }} />
          {:else if current.kind === 'surface'}
            <SurfaceCard surface={current.surface} bare />
          {:else if current.kind === 'listed'}
            {@const item = current.item}
            {@const act = attentionAct(item)}
            <div class="elsewhere">
              <p>{attentionWords(item, activityClock.now).why}</p>
              {#if act.act}
                <button type="button" class="go" data-testid="question-queue-go" onclick={() => openListed(item)}>{act.label}</button>
              {/if}
            </div>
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
          </div>
        {/key}
      </div>
      <footer>
        <span class="spacer"></span>
        <button type="button" class="skip" data-testid="question-queue-skip" onclick={skip}
          aria-keyshortcuts="S Alt+S"
          title="Skip (S): come back to it after the others. Nothing is sent; it stays waiting.">Skip <kbd>S</kbd></button>
      </footer>
      {/if}
      {#if error}<div class="error" role="alert">{error}</div>{/if}
      <QuestionChanged {hold} />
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
  /* A post's card scrolls inside itself and keeps its Answer row in view under the scroll. Scrolled as a whole, that
     row went under this dialog's footer, half shown, on any question taller than the window. */
  .qq-body.post {
    display: flex;
    flex-direction: column;
    padding: 0;
  }
  .qq-body.post .qq-question {
    display: flex;
    flex-direction: column;
    flex: 0 1 auto;
    min-height: 0;
  }
  .qq-body.post :global(.post-card),
  .qq-body.post :global(.post-card > .scroll) {
    flex: 0 1 auto;
  }
  /* Many or long actions in a small window: the row scrolls. */
  .qq-body.post :global(.post-card > .acts) {
    flex: none;
    max-height: 30vh;
    overflow-y: auto;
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
  .skipped,
  .again {
    color: var(--fg-muted);
    font-size: 11px;
    padding: 1px 6px;
    border: 1px solid var(--border-color);
    border-radius: 999px;
  }
  footer {
    flex: 0 0 auto;
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 14px 10px;
    border-top: 1px solid var(--border-color);
  }
  /* Secondary: an outline, never the primary fill an answer has. */
  .skip {
    background: none;
    color: var(--fg-muted);
  }
  .skip:hover {
    color: var(--fg-primary);
  }
  kbd {
    font-family: var(--font-mono);
    font-size: 10px;
    color: var(--fg-muted);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0 3px;
    margin-left: 4px;
  }
  .keys {
    padding: 8px 14px;
    border-bottom: 1px solid var(--border-color);
    font-size: 12px;
  }
  .keys dl {
    display: grid;
    grid-template-columns: max-content 1fr;
    gap: 3px 10px;
    margin: 0;
  }
  .keys dt kbd {
    margin: 0;
  }
  .keys dd {
    margin: 0;
    color: var(--fg-muted);
  }
  .help {
    padding: 0 7px;
  }
  .qq :global(button:focus-visible) {
    outline: 2px solid var(--focus-ring, var(--accent));
    outline-offset: 2px;
  }
  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0 0 0 0);
    white-space: nowrap;
  }
  .caught-up {
    padding: 22px 14px 18px;
    text-align: center;
  }
  .caught-up p {
    margin: 0 0 8px;
  }
  .done-line {
    font-weight: 600;
    font-size: 1.05em;
  }
  .tick {
    color: var(--intent-success, var(--accent-green));
  }
  .qq-question {
    animation: qq-in 140ms ease-out;
  }
  @keyframes qq-in {
    from {
      opacity: 0;
      transform: translateX(8px);
    }
  }
  @media (prefers-reduced-motion: reduce) {
    .qq-question {
      animation: none;
    }
  }
  .error {
    padding: 4px 14px 8px;
    color: var(--accent-red, #d66);
    font-size: 12px;
  }
</style>
