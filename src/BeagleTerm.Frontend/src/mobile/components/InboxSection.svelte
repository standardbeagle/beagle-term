<script lang="ts">
  /**
   * One section of the phone's inbox: a heading with its count, then its rows (or a line saying it is empty).
   *
   * Needs you is a ROUND of panels (needs-round.svelte.ts, the window's rule): one row is current. Answering or
   * dismissing it makes the next active one current and puts focus on its first option; Skip (or S, or a swipe up
   * on a question) sends it to the back without answering; ‹ › (or a swipe, or J/K and the arrows with a keyboard)
   * move between rows. Every row stays listed: the round orders and marks them, it does not hide them.
   */
  import { onDestroy, tick, untrack } from 'svelte';
  import { DISMISS_ALL_HINT, dismissAllLabel, asks } from '$lib/stores/post-model';
  import { clearsWithAll, dismissible, rowInforms, type InboxRow, type InboxSection } from '../inbox-model';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import { createNeedsRound } from '../needs-round.svelte';
  import { matchPanelKey, isTextField, isOption, optionsIn, pickOptionN, moveOption, confirmQuestion, PANEL_BINDINGS } from '$lib/utils/panel-keys';
  import type { SwipeDirection } from '$lib/utils/swipe-gesture';
  import { askedAs, createQuestionHold, HOLD_MS, ownActs } from '$lib/utils/question-hold.svelte';
  import QuestionChanged from '$lib/components/QuestionChanged.svelte';
  import InboxItem from './InboxItem.svelte';

  interface Props {
    store: MobileInboxStore;
    /** The section; `review` holds `notice` rows. */
    id: InboxSection | 'review';
    title: string;
    rows: InboxRow[];
    empty?: string;
    /** The row a tapped notification points at, if it is in this section. */
    focusKey?: string | null;
    /** Offers "Clear all" for the section's clearable rows (Needs you, Done). */
    clearable?: boolean;
  }

  let { store, id, title, rows, empty, focusKey = null, clearable = false }: Props = $props();

  // --- Needs you: the round -----------------------------------------------------------------------
  const paged = $derived(id === 'needs');
  // svelte-ignore state_referenced_locally
  const round = id === 'needs' ? createNeedsRound(() => rows) : null;
  onDestroy(() => round?.destroy());
  const shown = $derived.by(() => {
    if (!paged || !round) return rows;
    const byKey = new Map(rows.map((r) => [r.key, r]));
    return round.order.map((k) => byKey.get(k)!).filter(Boolean);
  });

  /**
   * A question (answered, skipped) or a notice (dismissed, read)? Questions never take Esc or a swipe up as an answer.
   * The daemon's rule (`InboxRule.IsQuestion`): a post that asks, or a call to act with no buttons that takes a reply;
   * a call to act WITH buttons is a notice, though a reply box is offered on it too.
   */
  const isQuestion = (r: InboxRow): boolean => {
    if (r.kind !== 'post') return true;
    const p = r.post;
    if (p.question || p.surface || p.round) return true;
    return asks(p) && p.actions.length === 0;
  };

  let sectionEl = $state<HTMLElement | null>(null);
  let announcement = $state('');
  const HINT_KEY = 'bt.mobile.swipeHint';
  let hintSeen = $state(readHint());
  function readHint(): boolean {
    try {
      return typeof localStorage !== 'undefined' && localStorage.getItem(HINT_KEY) === '1';
    } catch {
      return true;
    }
  }
  function seeHint() {
    hintSeen = true;
    try {
      localStorage.setItem(HINT_KEY, '1');
    } catch {
      // Private mode: the hint shows again next time.
    }
  }

  function rowEl(key: string | null): HTMLElement | null {
    if (!key || !sectionEl) return null;
    return Array.from(sectionEl.querySelectorAll<HTMLElement>('[data-testid="mobile-row"]')).find((el) => el.dataset.rowKey === key) ?? null;
  }

  /** The current row, into view, with focus on its first option (or its first control). */
  function focusCurrent() {
    const el = rowEl(round?.current ?? null);
    if (!el) return;
    const reduce = typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;
    el.scrollIntoView?.({ block: 'nearest', behavior: reduce ? 'auto' : 'smooth' });
    const first = optionsIn(el).find((o) => !(o as HTMLButtonElement).disabled)
      ?? el.querySelector<HTMLElement>('.actions button:not([disabled]), .acts button:not([disabled]), textarea:not([disabled])');
    (first ?? el).focus({ preventScroll: true });
  }

  // Rows are answered where they stand, by touch: one that goes by itself, or one that comes in above, puts another
  // question under a finger already on its way down.
  const hold = createQuestionHold();
  let stood: Array<{ key: string; as: string }> = [];
  /** When a row's own question last became another one. */
  const askedAnew = new Map<string, number>();
  /** A page read over the whole screen holds its row's question alone: what other rows do moves nothing under the finger there. */
  function heldOnlyBelow(e: Event): boolean {
    const over = (e.target as Element | null)?.closest('[role="dialog"]')?.closest<HTMLElement>('[data-testid="mobile-row"]');
    return !!over && Date.now() - (askedAnew.get(over.dataset.rowKey ?? '') ?? -Infinity) >= HOLD_MS;
  }
  function stopClick(e: Event) {
    if (!heldOnlyBelow(e)) hold.stopClick(e);
  }
  $effect(() => {
    const now = paged ? shown.map((r) => ({ key: r.key, as: r.kind === 'post' ? askedAs(r.post) : r.key })) : [];
    untrack(() => {
      const before = stood;
      stood = now;
      const gone = before.filter((b) => !now.some((n) => n.as === b.as));
      const last = now.findLastIndex((n) => before.some((b) => b.as === n.as));
      const came = now.filter((n) => !before.some((b) => b.as === n.as));
      for (const g of gone) askedAnew.delete(g.key);
      for (const n of came) if (before.some((b) => b.key === n.key)) askedAnew.set(n.key, Date.now());
      // One that Undo brought back came by the user's own press.
      const cameAbove = came.some((n) => now.indexOf(n) < last && !ownActs.has(n.key));
      const byItself = gone.some((g) => !ownActs.has(g.key));
      if (now.length && (byItself || cameAbove)) hold.replaced(false, byItself);
      else if (now.length && gone.length) hold.replaced(true);
      for (const r of [...gone, ...came]) ownActs.undo(r.key);
    });
  });

  // The current row moved on its own (answered or dismissed here, or on another client): say so, and when the
  // user was working in Needs you, the keyboard goes with it.
  let lastCurrent: string | null = null;
  let lastCount = 0;
  $effect(() => {
    if (!round) return;
    const cur = round.current;
    const n = round.count;
    const gone = lastCurrent !== null && !rows.some((r) => r.key === lastCurrent);
    const wasHere = !!sectionEl && sectionEl.contains(document.activeElement);
    if (round.caughtUp && lastCount > 0) announcement = 'All caught up';
    else if (gone && n < lastCount) announcement = `Answered, ${n} left`;
    lastCount = n;
    if (cur !== lastCurrent) {
      const follow = gone && (wasHere || document.activeElement === document.body);
      lastCurrent = cur;
      if (follow) void tick().then(focusCurrent);
    }
  });

  function go(delta: 1 | -1) {
    round?.step(delta);
    void tick().then(focusCurrent);
  }

  function skip(key?: string) {
    round?.skip(key ?? round.current);
    announcement = `Skipped. ${round?.count ?? 0} waiting`;
    lastCurrent = round?.current ?? null;
    void tick().then(focusCurrent);
  }

  function swiped(r: InboxRow, d: SwipeDirection) {
    seeHint();
    if (d === 'left') go(1);
    else if (d === 'right') go(-1);
    else if (isQuestion(r)) skip(r.key);
    else if (dismissible(r) && !hold.blocks(new Event('swipe'))) store.swipeClear(r);
  }

  function onKey(event: KeyboardEvent) {
    if (!round || !sectionEl || event.defaultPrevented) return;
    const active = document.activeElement;
    const el = (active?.closest?.('[data-testid="mobile-row"]') as HTMLElement | null) ?? rowEl(round.current);
    const row = rows.find((r) => r.key === el?.dataset.rowKey);
    if (!el || !row) return;
    const question = isQuestion(row);
    const onOption = isOption(el, active);
    const action = matchPanelKey(event, {
      kind: question ? 'question' : 'update',
      inText: isTextField(active),
      onOption,
      dismissible: dismissible(row),
      escDismisses: true
    });
    if (!action) return;
    if ((event.repeat || !heldOnlyBelow(event)) && hold.blocksKey(event, action.type, onOption)) {
      event.preventDefault();
      event.stopPropagation();
      return;
    }
    const multiple = row.kind === 'post' && !!row.post.question?.multiple;
    let handled = true;
    switch (action.type) {
      case 'next':
        go(1);
        break;
      case 'prev':
        go(-1);
        break;
      case 'first':
        round.goTo(0);
        void tick().then(focusCurrent);
        break;
      case 'last':
        round.goTo(round.count - 1);
        void tick().then(focusCurrent);
        break;
      case 'skip':
        skip(row.key);
        break;
      case 'dismiss':
        void store.dismiss(row);
        break;
      case 'close':
        (active as HTMLElement | null)?.blur?.();
        break;
      case 'mark-read':
        if (row.kind === 'post') void store.markRead(row.post);
        break;
      case 'pick':
        handled = pickOptionN(el, action.n, multiple);
        break;
      case 'option-next':
        moveOption(el, active, 1);
        break;
      case 'option-prev':
        moveOption(el, active, -1);
        break;
      case 'help':
        helpOpen = !helpOpen;
        break;
      case 'submit-text': {
        const send = el.querySelector<HTMLElement>('[data-testid="mobile-send"]');
        handled = !!send && !(send as HTMLButtonElement).disabled;
        if (handled) send!.click();
        break;
      }
      case 'confirm': {
        if (active instanceof HTMLButtonElement && !isOption(el, active)) {
          handled = false;
          break;
        }
        if (question) {
          handled = confirmQuestion(el, active, el.querySelector<HTMLElement>('[data-testid="mobile-send"]'), {
            multiple,
            recommended: optionsIn(el).find((o) => o.querySelector('.rec')) ?? null
          }) || isOption(el, active);
        } else {
          const act = el.querySelector<HTMLElement>('[data-testid="mobile-got-it"], .actions button:not([disabled])');
          handled = !!act;
          act?.click();
        }
        break;
      }
    }
    if (handled) {
      event.preventDefault();
      event.stopPropagation();
    }
  }
  let helpOpen = $state(false);

  /** Under To review: what "Dismiss all" takes. What wants something done has its own ✕. */
  const informs = $derived(id === 'review' ? rows.filter(rowInforms) : []);
  /** What "Clear all" clears: this section's rows that can be cleared on their host. */
  const clearRows = $derived(clearable ? rows.filter(clearsWithAll) : []);
  let clearing = $state(false);
  let clearError = $state<string | null>(null);

  async function clearAll(): Promise<void> {
    if (clearing) return;
    clearing = true;
    clearError = null;
    try {
      clearError = await store.clearAll(clearRows);
    } finally {
      clearing = false;
    }
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<section class="section" data-testid="mobile-section-{id}" data-section={id} aria-labelledby="mobile-h-{id}"
  bind:this={sectionEl} onkeydown={paged ? onKey : undefined}>
  <h2 id="mobile-h-{id}">
    {title}
    {#if rows.length}<span class="count" data-section={id}>{rows.length}</span>{/if}
    {#if paged && round && rows.length > 1}
      <span class="pager">
        <button type="button" class="nav" data-testid="mobile-needs-prev" aria-label="Previous" aria-keyshortcuts="K ArrowUp" onclick={() => go(-1)}>&#x2039;</button>
        <span class="pos" data-testid="mobile-needs-position">{round.index + 1} / {round.count}</span>
        <button type="button" class="nav" data-testid="mobile-needs-next" aria-label="Next" aria-keyshortcuts="J ArrowDown" onclick={() => go(1)}>&#x203A;</button>
      </span>
    {/if}
    {#if paged && round && round.skippedCount > 0}
      <span class="skipped" data-testid="mobile-needs-skipped">{round.skippedCount} skipped</span>
    {/if}
    {#if paged && rows.length}
      <button type="button" class="keyhelp" data-testid="mobile-keys" aria-expanded={helpOpen} aria-label="Keyboard keys"
        aria-keyshortcuts="?" onclick={() => (helpOpen = !helpOpen)}>?</button>
    {/if}
    {#if informs.length}
      <button type="button" class="clear" onclick={() => store.dismissAll(informs)}
        data-testid="mobile-dismiss-all" title={DISMISS_ALL_HINT}>{dismissAllLabel(informs.length)}</button>
    {/if}
    {#if clearRows.length}
      <button type="button" class="clear" disabled={clearing} onclick={() => void clearAll()}
        data-testid="mobile-clear-all" data-section={id}>Clear all</button>
    {/if}
  </h2>
  {#if paged}<p class="visually-hidden" role="status" aria-live="polite" data-testid="mobile-needs-announce">{announcement}</p>{/if}
  {#if helpOpen}
    <dl class="keys" data-testid="mobile-keys-list">
      {#each PANEL_BINDINGS as b (b.keys)}<dt><kbd>{b.keys}</kbd></dt><dd>{b.description}</dd>{/each}
      <dt>Swipe</dt><dd>Left / right: next / previous. Up from a title: skip a question, dismiss a notice</dd>
    </dl>
  {/if}
  {#if paged && rows.length > 1 && !hintSeen}
    <p class="hint" data-testid="mobile-swipe-hint">Swipe for next
      <button type="button" class="hint-x" aria-label="Got it" onclick={seeHint}>✕</button></p>
  {/if}
  {#if clearError}<p class="error" role="alert">{clearError}</p>{/if}
  {#if paged}<QuestionChanged {hold} aboveBar />{/if}
  {#if shown.length}
    <!-- A feed is a div of articles, not a list (ARIA in HTML: role=feed is not allowed on <ul>). -->
    <svelte:element this={paged ? 'div' : 'ul'} class="rows" role={paged ? 'feed' : undefined} aria-busy={paged ? 'false' : undefined}
      onclickcapture={paged ? stopClick : undefined}>
      {#each shown as row (row.key)}
        <svelte:element this={paged ? 'div' : 'li'}>
          {#if paged && round}
            <InboxItem {store} {row} focused={row.key === focusKey}
              current={row.key === round.current} skipped={round.isSkipped(row.key)}
              onskip={isQuestion(row) ? () => skip(row.key) : undefined}
              onswipe={(d) => swiped(row, d)}
              onfocusin={() => round.select(row.key)} />
          {:else}
            <InboxItem {store} {row} focused={row.key === focusKey} />
          {/if}
        </svelte:element>
      {/each}
    </svelte:element>
  {:else if paged && round?.caughtUp}
    <p class="empty caught-up" role="status" data-testid="mobile-caught-up">&#x2713; All caught up</p>
  {:else if empty}
    <p class="empty">{empty}</p>
  {/if}
</section>

<style>
  .section {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  h2 {
    display: flex;
    align-items: center;
    gap: 8px;
    font-size: 13px;
    font-weight: 650;
    color: var(--text-muted);
    padding: 0 4px;
  }

  .clear {
    margin-left: auto;
    min-height: 44px;
    padding: 0 12px;
    border: none;
    border-radius: 10px;
    background: transparent;
    color: var(--accent);
    font: inherit;
    font-size: 14px;
    font-weight: 600;
    touch-action: manipulation;
  }

  .clear:disabled {
    opacity: 0.5;
  }

  .pager {
    display: inline-flex;
    align-items: center;
    gap: 2px;
  }

  .nav,
  .keyhelp,
  .hint-x {
    min-width: 44px;
    min-height: 44px;
    border: none;
    background: transparent;
    color: var(--accent);
    font: inherit;
    font-size: 20px;
    touch-action: manipulation;
  }

  .keyhelp {
    font-size: 15px;
  }

  .pos,
  .skipped {
    font-size: 13px;
    font-variant-numeric: tabular-nums;
  }

  .hint {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 0 4px 0 12px;
    border-radius: 10px;
    background: var(--surface-overlay);
    color: var(--text-muted);
    font-size: 14px;
  }

  .hint-x {
    font-size: 14px;
  }

  .keys {
    display: grid;
    grid-template-columns: max-content 1fr;
    gap: 4px 10px;
    padding: 8px 12px;
    font-size: 14px;
  }

  .keys dd {
    color: var(--text-muted);
  }

  .caught-up {
    border-style: solid;
    color: var(--text-primary);
    font-weight: 600;
  }

  .visually-hidden {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0 0 0 0);
    white-space: nowrap;
  }

  .error {
    font-size: 14px;
    color: var(--intent-error);
    padding: 0 4px;
  }

  .count {
    min-width: 20px;
    height: 20px;
    padding: 0 6px;
    border-radius: 10px;
    background: var(--surface-overlay);
    color: var(--text-primary);
    font-size: 12px;
    line-height: 20px;
    text-align: center;
  }

  .count[data-section='needs'] {
    background: var(--accent-orange, var(--intent-warning));
    color: var(--on-attention);
  }

  .rows {
    list-style: none;
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  .empty {
    padding: 14px 12px;
    border-radius: 12px;
    border: 1px dashed var(--border);
    color: var(--text-muted);
    font-size: 15px;
  }

  /* A phone on its side (MobileApp): the row above the card is one line. The hint is for a phone held upright, where
     the card fills the width a thumb swipes. */
  @media (orientation: landscape) and (max-height: 500px) {
    .section { gap: 4px; }
    .hint { display: none; }
  }
</style>
