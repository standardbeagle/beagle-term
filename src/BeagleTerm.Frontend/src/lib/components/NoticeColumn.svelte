<script lang="ts">
  /**
   * The desktop's notice column: one project notice read at a readable width, docked on the right of the
   * desktop's tiles at full height, or above them at full width when the room is narrow or portrait
   * (`placement`, decided by NoticeFrame) — opened from the rail's queue ("Open beside"), switched by
   * opening another, resized from the edge it shares with the tiles (its left one, or its bottom one on
   * top), closed with its ×. Not a modal: the terminals stay usable beside it.
   *
   * On top it is as high as its content up to a share of the room, or the height the user dragged it to;
   * the post scrolls inside it and its buttons stay below. Moving between the two changes attributes and
   * styles only, never an element: what is being typed stays.
   *
   * It renders what the notices store holds for its binding (noticeColumn), never a copy of its own:
   * a re-post under the same key updates it in place, and a notice that leaves stays on screen as its
   * last copy, marked withdrawn / dismissed / removed — never vanishing under the reader. Actions,
   * Mark read and Dismiss do what they do in the rail (notice-acts.ts is the one copy).
   *
   * The post itself is the one card (PostCard): a question is answered here, in place, and the answer
   * goes to the agent that asked. A post that asked and was closed (answered, dismissed, withdrawn) stays
   * on screen as the record of how it ended — unless another question is waiting: answering or
   * dismissing a question here opens the next active one in its place (the window's question round,
   * `questions.svelte.ts`), else the project's next notice, and Skip moves on without answering. None
   * left: "All caught up", and the column closes itself (CAUGHT_UP_MS) — one act on the last item puts
   * it away, never a second click on × (model `question-panel-close`).
   *
   * Its × (and Esc) closes the whole column in one press, whatever waits, and does nothing else: it never
   * dismisses, never moves to the next message (panel-close.ts). What waits stays in the queue and the
   * Inbox. Moving between messages has its own controls — ‹ 1 of 3 › in the header, J/K — and so do the
   * acts on one: Dismiss (the card's, or D), and Mark read, which marks the message read and moves on.
   * Mark read is drawn twice on a notice, at the bottom of the card and as a labelled ✓ pill in the
   * header, set apart from the × so the one is never pressed for the other.
   *
   * Keys while focus is in the column (`utils/panel-keys.ts`, one model for every panel): 1–9, Enter,
   * S to skip, J/K and ↑/↓ through the project's notices, Home/End, R to mark read, D to dismiss a
   * notice, Esc to close the column (as its ×: it never answers or dismisses), ? for the list.
   */
  import { onMount, untrack } from 'svelte';
  import { notices, posts, inQueue, asks, isCurrent, type NoticeGoneReason, type Post } from '$lib/stores/posts.svelte';
  import { questionsStore } from '$lib/stores/questions.svelte';
  import { railStore } from '$lib/stores/rail.svelte';
  import { matchPanelKey, isTextField, isOption, optionsIn, pickOptionN, moveOption, confirmQuestion, PANEL_BINDINGS } from '$lib/utils/panel-keys';
  import { actsOnQuestion, askedAs, createQuestionHold, ownActs } from '$lib/utils/question-hold.svelte';
  import QuestionChanged from '$lib/components/QuestionChanged.svelte';
  import PostCard from '$lib/components/posts/PostCard.svelte';
  import { given } from '$lib/stores/given.svelte';
  import {
    noticeColumn, NOTICE_COLUMN_MIN_WIDTH, NOTICE_COLUMN_MAX_WIDTH, NOTICE_COLUMN_DEFAULT_WIDTH,
    NOTICE_COLUMN_MIN_HEIGHT, NOTICE_COLUMN_MAX_HEIGHT
  } from '$lib/stores/notice-column.svelte';
  import { noticePanelMaxHeight, TIGHT_HEIGHT, type NoticePlacement } from '$lib/utils/notice-placement';
  import { startPointerDrag } from '$lib/utils/pointer-drag';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { callsToAct, kindWord, noticeHeadline } from '$lib/utils/notice-acts';
  import { ACCEPTED_MS, acceptedWord } from '$lib/utils/post-answer';
  import { questionKeys, questionTakingOver } from '$lib/utils/post-placement';
  import { closePanel } from '$lib/utils/panel-close';

  interface Props {
    desktopId: string;
    /** Beside the tiles or above them. */
    placement?: NoticePlacement;
    /** The height of the area it shares with the tiles, once measured. */
    areaHeight?: number | null;
    /** The user took the resize handle, or let it go. */
    onResizing?: (dragging: boolean) => void;
  }

  let { desktopId, placement = 'side', areaHeight = null, onResizing = () => {} }: Props = $props();

  const overlays: ReturnType<typeof getOverlayManager> | undefined = (() => {
    try {
      return getOverlayManager();
    } catch {
      return undefined;
    }
  })();

  const GONE_WORD: Record<NoticeGoneReason, string> = {
    withdrawn: 'Withdrawn by the agent that posted it.',
    dismissed: 'Dismissed.',
    'over-cap': "Removed: its host's notice limit was reached.",
    removed: 'No longer posted on its host.'
  };

  const ref = $derived(noticeColumn.refOf(desktopId));
  const held = $derived(ref ? notices.find(ref.hostKey, ref.noticeId) : undefined);
  /** In the queue: a post that asked and was closed is still held (the record), but it left the queue. */
  const live = $derived(held && inQueue(held) ? held : undefined);
  const gone = $derived(ref && !held ? notices.gone(ref.hostKey, ref.noticeId) : undefined);
  const shown = $derived(held ?? gone?.notice);
  /** `live`, a reason it left, `missing` (its host listed without it) or `waiting` (host not heard yet). */
  const status = $derived<'live' | 'waiting' | 'missing' | NoticeGoneReason>(
    live ? 'live'
      : held ? (held.state === 'withdrawn' ? 'withdrawn' : 'dismissed')
      : gone ? gone.reason : ref && notices.listed(ref.hostKey) ? 'missing' : 'waiting'
  );

  /** Another post opens here by itself, and the user may be pressing on the one before still. */
  const hold = createQuestionHold();
  // Asked anew under the same id: the card stays, the question does not.
  let liveAs: { id: string; as: string } | null = null;
  $effect(() => {
    const now = live && (live.answerable || live.actions.length > 0) ? { id: `${live.hostKey}\u0000${live.id}`, as: askedAs(live) } : null;
    untrack(() => {
      if (now && liveAs && now.id === liveAs.id && now.as !== liveAs.as) hold.replaced(false);
      liveAs = now;
    });
  });

  /**
   * A button of the notice shown was accepted while it was open here: the card says so (`acceptedWord`) for a moment, then
   * the notice goes by itself. Not for one opened again later, which keeps its line and stays.
   */
  let confirming = $state(false);
  let unpressedAt: string | null = null;
  let confirmingAt: string | null = null;
  $effect(() => {
    const at = ref ? `post:${ref.hostKey}:${ref.noticeId}` : null;
    const waits = !!live && !live.pressed;
    // An agent's buttons can be pressed again: its notice says it and stays.
    const said = live && !live.from.processId ? acceptedWord(live) : null;
    untrack(() => {
      if (waits) {
        unpressedAt = at;
        confirming = false;
      } else if (said && at && unpressedAt === at) {
        unpressedAt = null;
        confirmingAt = at;
        confirming = true;
        announcement = said;
      } else if (at !== confirmingAt) confirming = false;
    });
  });

  // A new question takes over a column left on a finished one (a finished interview stayed on screen
  // while the next one waited only in the Inbox). Only one that arrives after the column last changed:
  // `known` is the questions there were then. Plain, not reactive: read by the effect that writes it.
  let known = new Set<string>();
  let knownFor: string | null = null;
  $effect(() => {
    const at = ref ? `${ref.hostKey}\u0000${ref.noticeId}` : null;
    const questions = notices.questions;
    const current = shown;
    const says = confirming;
    untrack(() => {
      if (at !== knownFor) {
        knownFor = at;
        known = questionKeys(questions);
        return;
      }
      if (says) return;
      // A question that arrived while the shown one was still live is new to it too: it takes over
      // once the shown one finishes.
      const next = questionTakingOver(current, questions, known);
      if (next) {
        hold.replaced(!caughtUp && !!current && ownActs.has(askedAs(current)), false);
        noticeColumn.open(desktopId, next);
      }
    });
  });

  let error = $state<string | null>(null);

  // --- The next question, Skip, and the keys -------------------------------------------------
  const questionKeyOf = (p: { hostKey: string; id: string }) => `post:${p.hostKey}:${p.id}`;
  /** The shown notice asks and can still be answered. */
  const asking = $derived(!!live && live.answerable);
  /**
   * The answer given here has not arrived: it waits for its computer (and can be taken back), or came too late.
   * The column stays on it, or the user would never read how it ended. Dismissing the question after that is
   * the user's word that it has been read.
   */
  const undelivered = $derived.by(() => {
    if (!shown || shown.answer || shown.state === 'dismissed' || gone?.reason === 'dismissed') return false;
    const sent = given.find('answer', shown.hostKey, shown.id);
    return !!sent && sent.state !== 'delivered';
  });
  /** Nothing else waits after the last question here was answered or dismissed. */
  let caughtUp = $state(false);
  /** The binding "All caught up" was said for: opening anything else takes it back. */
  let caughtUpAt: string | null = null;
  /** How long "All caught up" stays before the column closes itself (as the questions queue). */
  const CAUGHT_UP_MS = 2500;
  let announcement = $state('');
  let helpOpen = $state(false);
  let columnEl = $state<HTMLElement | null>(null);

  function openPost(p: Pick<Post, 'hostKey' | 'id' | 'windowKey'>) {
    noticeColumn.open(desktopId, { hostKey: p.hostKey, id: p.id, windowKey: p.windowKey });
    // The keyboard follows into the next one when it was in the column.
    if (columnEl?.contains(document.activeElement)) {
      queueMicrotask(() => requestAnimationFrame(() => focusFirstIn()));
    }
  }

  function focusFirstIn() {
    if (!columnEl) return;
    const first = optionsIn(columnEl).find((o) => !(o as HTMLButtonElement).disabled)
      ?? columnEl.querySelector<HTMLElement>('.acts button:not([disabled]), textarea:not([disabled])');
    (first ?? columnEl).focus();
  }

  /** The next active question after `key` (posts only: the column draws posts), opened here. */
  function advance(key: string, skip = false): boolean {
    const next = questionsStore().nextAfter(key, { skip, only: (q) => q.kind === 'post' });
    if (next && next.kind === 'post' && next.key !== key) {
      openPost(next.post);
      return true;
    }
    return false;
  }

  // The question on screen was answered or dismissed (here, or anywhere else): the next one opens.
  let wasAsking: string | null = null;
  /** The binding whose answer was seen on its way: one opened again from the Inbox never asked here. */
  let wasOnItsWay: string | null = null;
  let wasAskedAs = '';
  $effect(() => {
    const key = live && live.answerable ? questionKeyOf(live) : null;
    const as = live ? askedAs(live) : '';
    const at = ref ? `post:${ref.hostKey}:${ref.noticeId}` : null;
    const waits = undelivered;
    const says = confirming;
    untrack(() => {
      if (says) return;
      if (key) {
        wasAsking = key;
        wasOnItsWay = null;
        wasAskedAs = as;
        caughtUp = false;
        return;
      }
      const arrived = !waits && !!at && wasOnItsWay === at && !caughtUp;
      wasOnItsWay = waits ? at : null;
      if (at && (wasAsking === at || arrived)) {
        const from = at;
        wasAsking = null;
        // An answer that arrived for a question opened again is nobody's press here.
        hold.replaced(!arrived && ownActs.has(wasAskedAs));
        if (!advance(from)) {
          // No question left: the project's next notice, else nothing is waiting and the column goes.
          const rest = panels.filter((n) => questionKeyOf(n) !== from && inQueue(n));
          if (rest.length) {
            openPost(rest[0]);
            announcement = 'Answered';
            return;
          }
          caughtUp = true;
          caughtUpAt = at;
          announcement = waits ? 'Answered' : 'All caught up';
        } else {
          announcement = `Answered, ${notices.questions.length} left`;
        }
      } else {
        wasAsking = null;
      }
    });
  });

  // The accepted press was said: the next one, as after an answer or a dismissal, else the column goes.
  $effect(() => {
    if (!confirming) return;
    const from = confirmingAt;
    const t = setTimeout(() => {
      confirming = false;
      // One that asked, too: the effect above opens what is next.
      if (wasAsking === from) return;
      const rest = panels.filter((n) => questionKeyOf(n) !== from && inQueue(n));
      if (!rest.length) return close();
      hold.replaced(false, false);
      openPost(rest[0]);
    }, ACCEPTED_MS);
    return () => clearTimeout(t);
  });

  // Nothing left: say so, briefly, then go. Anything opened meanwhile keeps the column.
  $effect(() => {
    const at = ref ? `post:${ref.hostKey}:${ref.noticeId}` : null;
    if (!caughtUp) return;
    if (at !== caughtUpAt) {
      caughtUp = false;
      return;
    }
    if (undelivered) return;
    const t = setTimeout(close, CAUGHT_UP_MS);
    return () => clearTimeout(t);
  });

  function skip() {
    if (!live) return;
    if (!advance(questionKeyOf(live), true)) railStore.say('Nothing else is waiting: this is the only question');
    else announcement = 'Skipped';
  }

  /** The project's current notices, the column's "panels" for J/K: the rail's list, the one shown here included. */
  const panels = $derived(ref?.windowKey ? notices.listsFor(ref.windowKey, desktopId).current : []);

  /**
   * The notices shown in this column since it opened. Reading one takes it out of `panels` (the
   * project's current list) as soon as the next is open, so stepping and "2 of 3" go over `stepList`:
   * the current ones plus those already looked at here, in the project's own order. Forgotten when
   * the column closes.
   */
  let visited = $state<ReadonlySet<string>>(new Set());
  const visitKey = (n: { hostKey: string; id: string }) => `${n.hostKey}:${n.id}`;
  $effect(() => {
    if (!ref) {
      if (untrack(() => visited.size)) visited = new Set();
      return;
    }
    const key = `${ref.hostKey}:${ref.noticeId}`;
    if (!untrack(() => visited.has(key))) visited = new Set([...untrack(() => visited), key]);
  });
  const stepList = $derived(ref?.windowKey
    ? notices.forProject(ref.windowKey).filter((n) => isCurrent(n) || visited.has(visitKey(n))
      || (n.hostKey === ref.hostKey && n.id === ref.noticeId))
    : []);

  function stepPanel(to: 'next' | 'prev' | 'first' | 'last') {
    if (!stepList.length || !ref) return;
    const i = to === 'first' ? 0 : to === 'last' ? stepList.length - 1
      : (Math.max(0, at) + (to === 'next' ? 1 : -1) + stepList.length) % stepList.length;
    openPost(stepList[i]);
  }

  /** Where the shown notice is among those stepped through, for "1 of 3"; -1 when it is not one of them. */
  const at = $derived(ref ? stepList.findIndex((n) => n.hostKey === ref.hostKey && n.id === ref.noticeId) : -1);

  /**
   * Mark read and move on: the header's ✓ and the card's Mark read. The next message opens; with none
   * other, the column has nothing left to show and goes.
   */
  function markReadAndNext() {
    const p = live;
    if (!p) return;
    if (!p.cleared) void posts.clear([p]).then(report);
    hold.replaced(true);
    const rest = panels.filter((n) => !(n.hostKey === p.hostKey && n.id === p.id));
    if (!rest.length) {
      close();
      return;
    }
    const i = panels.findIndex((n) => n.hostKey === p.hostKey && n.id === p.id);
    openPost(i >= 0 && i + 1 < panels.length ? panels[i + 1] : rest[0]);
    announcement = 'Marked read';
  }

  async function dismissShown() {
    // Held across the await: once the dismissal lands, `live` (derived from the store) is gone.
    const p = live;
    if (!p) return;
    const at = panels.findIndex((n) => n.hostKey === p.hostKey && n.id === p.id);
    const refused = await posts.dismiss([p]);
    if (refused) {
      error = refused;
      return;
    }
    announcement = 'Dismissed';
    const rest = panels.filter((n) => !(n.hostKey === p.hostKey && n.id === p.id));
    if (rest.length) openPost(rest[Math.min(Math.max(0, at), rest.length - 1)]);
    else close();
  }

  /** Dismissed (the card's Dismiss, or D): a question's next one is opened by the effect above; a notice's next is the queue's. */
  function afterDismiss(p: Post) {
    if (asks(p)) return;
    hold.replaced(true);
    const rest = panels.filter((n) => !(n.hostKey === p.hostKey && n.id === p.id));
    if (rest.length) openPost(rest[0]);
    else close();
  }

  function onKey(event: KeyboardEvent) {
    if (event.defaultPrevented || !columnEl || !shown) return;
    const active = document.activeElement;
    const action = matchPanelKey(event, {
      kind: asking ? 'question' : 'update',
      inText: isTextField(active),
      onOption: isOption(columnEl, active),
      dismissible: !!live
    });
    if (!action) return;
    if (actsOnQuestion(action.type) && hold.blocks(event)) {
      event.preventDefault();
      event.stopPropagation();
      return;
    }
    const multiple = !!shown.question?.multiple;
    let handled = true;
    switch (action.type) {
      case 'close':
        if (helpOpen) helpOpen = false;
        else closeColumn();
        break;
      case 'dismiss':
        void dismissShown();
        break;
      case 'skip':
        skip();
        break;
      case 'mark-read':
        markReadAndNext();
        break;
      case 'next':
      case 'prev':
      case 'first':
      case 'last':
        stepPanel(action.type);
        break;
      case 'pick':
        handled = pickOptionN(columnEl, action.n, multiple);
        break;
      case 'option-next':
        moveOption(columnEl, active, 1);
        break;
      case 'option-prev':
        moveOption(columnEl, active, -1);
        break;
      case 'help':
        helpOpen = !helpOpen;
        break;
      case 'submit-text': {
        const send = columnEl.querySelector<HTMLElement>('[data-testid="post-send"]');
        handled = !!send && !(send as HTMLButtonElement).disabled;
        if (handled) send!.click();
        break;
      }
      case 'confirm': {
        if (active instanceof HTMLButtonElement && !isOption(columnEl, active)) {
          handled = false;
          break;
        }
        if (asking) {
          const recommended = optionsIn(columnEl).find((o) => o.querySelector('.rec')) ?? null;
          handled = confirmQuestion(columnEl, active, columnEl.querySelector<HTMLElement>('[data-testid="post-send"]'), { multiple, recommended })
            || isOption(columnEl, active);
        } else {
          // A notice: its first action, else its page.
          const act = columnEl.querySelector<HTMLElement>('.acts button:not(.link):not([disabled])');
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

  // A different notice is a fresh start: an error about the last one is not about this one.
  let errorFor = '';
  $effect(() => {
    const id = ref ? `${ref.hostKey}\u0000${ref.noticeId}` : '';
    if (id !== errorFor) {
      errorFor = id;
      error = null;
    }
  });

  let stopDrag: (() => void) | null = null;
  let resizing = $state(false);

  const onTop = $derived(placement === 'top');
  /** On top: the tallest it may be here, as high as its content or at the height the user chose. */
  const maxHeight = $derived(areaHeight === null ? null : noticePanelMaxHeight(areaHeight, { chosen: noticeColumn.height !== null, asking }));
  /** The height a user may drag it to here. */
  const maxChosenHeight = $derived(Math.max(NOTICE_COLUMN_MIN_HEIGHT,
    areaHeight === null ? NOTICE_COLUMN_MAX_HEIGHT : Math.min(NOTICE_COLUMN_MAX_HEIGHT, noticePanelMaxHeight(areaHeight, { chosen: true, asking }))));
  const tight = $derived(areaHeight !== null && Math.min(areaHeight, onTop ? Math.min(maxHeight!, noticeColumn.height ?? Infinity) : Infinity) < TIGHT_HEIGHT);
  /** The height on screen, for the handle on top: fitting its content, only the layout knows it. */
  let drawnHeight = $state(0);
  $effect(() => {
    const el = columnEl;
    if (!el || !onTop) return;
    const measure = () => (drawnHeight = Math.round(el.getBoundingClientRect().height));
    measure();
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(measure);
    observer.observe(el);
    return () => observer.disconnect();
  });

  // Moved between the side and the top: the same elements, reflowed. What the user is typing in, or
  // has the keyboard on, stays in view.
  let placedAt: NoticePlacement | null = null;
  $effect(() => {
    const now = placement;
    const moved = placedAt !== null && placedAt !== now;
    placedAt = now;
    const focused = document.activeElement;
    if (moved && focused && focused !== columnEl && columnEl?.contains(focused)) focused.scrollIntoView?.({ block: 'nearest' });
  });

  onMount(() => {
    noticeColumn.loadSizes();
    // A drag in flight when this unmounts would strand its listeners, and the frame would wait for its end.
    return () => stopDrag?.();
  });

  function report(refused: string | null) {
    error = refused;
    // Refused after all: the reason stays.
    if (!refused) return;
    confirming = false;
    unpressedAt = null;
  }

  function close() {
    noticeColumn.close(desktopId);
  }

  /** The × and Esc: the whole column goes at once. Nothing is lost — what waits stays in the queue. */
  function closeColumn() {
    closePanel({ close });
  }

  /** Sets the height on top, within what this area allows: dragging past it must not store more than was seen. */
  const setHeight = (h: number, save = true) => noticeColumn.setHeight(Math.min(maxChosenHeight, h), save);

  function startResize(e: PointerEvent) {
    const top = onTop;
    const startX = e.clientX;
    const startY = e.clientY;
    const startWidth = noticeColumn.width;
    const chosenHeight = noticeColumn.height;
    const startHeight = top ? columnEl!.getBoundingClientRect().height : 0;
    let moved = false;
    // Docked on the right, dragging the left edge leftwards widens it; on top, the bottom edge downwards
    // makes it taller. The placement does not change during a drag (NoticeFrame), so `top` holds.
    stopDrag = startPointerDrag(e, {
      el: e.currentTarget as HTMLElement,
      immediate: true,
      onStart: () => {
        resizing = true;
        onResizing(true);
      },
      onMove: (ev) => {
        moved = true;
        if (top) setHeight(startHeight + (ev.clientY - startY), false);
        else noticeColumn.setWidth(startWidth - (ev.clientX - startX), false);
      },
      onEnd: (commit) => {
        stopDrag = null;
        resizing = false;
        // A press that never moved chose nothing: a panel that fits its content goes on fitting it.
        if (moved) {
          if (top) noticeColumn.setHeight(commit ? noticeColumn.height : chosenHeight, commit);
          else noticeColumn.setWidth(commit ? noticeColumn.width : startWidth, commit);
        }
        onResizing(false);
      }
    });
  }

  function resizeKey(e: KeyboardEvent) {
    const step = e.shiftKey ? 64 : 16;
    if (onTop) {
      const now = columnEl!.getBoundingClientRect().height;
      if (e.key === 'ArrowDown') setHeight(now + step);
      else if (e.key === 'ArrowUp') setHeight(now - step);
      else if (e.key === 'Home') setHeight(maxChosenHeight);
      else if (e.key === 'End') setHeight(NOTICE_COLUMN_MIN_HEIGHT);
      else return;
    } else if (e.key === 'ArrowLeft') noticeColumn.setWidth(noticeColumn.width + step);
    else if (e.key === 'ArrowRight') noticeColumn.setWidth(noticeColumn.width - step);
    else if (e.key === 'Home') noticeColumn.setWidth(NOTICE_COLUMN_MAX_WIDTH);
    else if (e.key === 'End') noticeColumn.setWidth(NOTICE_COLUMN_MIN_WIDTH);
    else return;
    e.preventDefault();
  }

  function resetSize() {
    if (onTop) noticeColumn.setHeight(null);
    else noticeColumn.setWidth(NOTICE_COLUMN_DEFAULT_WIDTH);
  }
</script>

{#if ref}
  <aside
    class="notice-column"
    class:resizing
    style:width={onTop ? null : `${noticeColumn.width}px`}
    style:height={onTop && noticeColumn.height !== null ? `${noticeColumn.height}px` : null}
    style:max-height={onTop && maxHeight !== null ? `${maxHeight}px` : null}
    data-placement={placement}
    data-tight={tight || undefined}
    aria-label={shown ? `Notice: ${noticeHeadline(shown)}` : 'Notice'}
    data-testid="notice-column"
    data-notice-id={ref.noticeId}
    data-status={status}
    data-asking={asking || undefined}
    tabindex="-1"
    bind:this={columnEl}
    onkeydown={onKey}
    onclickcapture={(e) => { if ((e.target as Element).closest('[data-testid="post-card"]')) hold.stopClick(e); }}
  >
    <!-- The ARIA window-splitter pattern, as the split panes' handles are. -->
    <!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
    <div
      class="resize-handle"
      role="separator"
      aria-orientation={onTop ? 'horizontal' : 'vertical'}
      aria-label="Resize notice column"
      aria-valuemin={onTop ? NOTICE_COLUMN_MIN_HEIGHT : NOTICE_COLUMN_MIN_WIDTH}
      aria-valuemax={onTop ? maxChosenHeight : NOTICE_COLUMN_MAX_WIDTH}
      aria-valuenow={onTop ? Math.min(maxChosenHeight, Math.max(NOTICE_COLUMN_MIN_HEIGHT, drawnHeight)) : noticeColumn.width}
      tabindex="0"
      onpointerdown={startResize}
      onkeydown={resizeKey}
      ondblclick={resetSize}
    ></div>
    <header>
      {#if shown}
        <span class="kind" class:warn={callsToAct(shown) || (shown.severity !== 'info' && !shown.resolved)}>{kindWord(shown)}</span>
        <span class="project" title={shown.projectName}>{shown.projectName}</span>
      {:else}
        <span class="kind">Notice</span>
      {/if}
      <span class="grow"></span>
      {#if shown && ref.windowKey}
        <button type="button" class="link" title="Show the project's notices in the rail" onclick={() => notices.openPanel(ref.windowKey, ref.noticeId)}>In rail</button>
      {/if}
      {#if stepList.length > 1 && at >= 0}
        <span class="nav" role="group" aria-label="Messages">
          <button type="button" class="link step" data-testid="notice-column-prev" aria-label="Previous message" title="Previous message (K)"
            onclick={() => stepPanel('prev')}>&#x2039;</button>
          <span class="count" data-testid="notice-column-count" aria-live="polite">{at + 1} of {stepList.length}</span>
          <button type="button" class="link step" data-testid="notice-column-next" aria-label="Next message" title="Next message (J)"
            onclick={() => stepPanel('next')}>&#x203A;</button>
        </span>
      {/if}
      {#if live && !asking}
        <button type="button" class="mark-read" data-testid="notice-column-mark-read" aria-keyshortcuts="R"
          aria-label="Mark read and go to the next message" title="Mark read (R): mark this message read and go to the next"
          onclick={markReadAndNext}><span aria-hidden="true">&#x2713;</span> Mark read</button>
      {/if}
      {#if asking}
        <button type="button" class="link" data-testid="notice-column-skip" aria-keyshortcuts="S Alt+S"
          title="Skip (S): go to the next question and come back to this one after. Nothing is sent." onclick={skip}>Skip <kbd>S</kbd></button>
      {/if}
      <button type="button" class="link" data-testid="notice-column-help" aria-expanded={helpOpen} aria-keyshortcuts="?"
        aria-label="Keyboard keys" title="Keyboard keys (?)" onclick={() => (helpOpen = !helpOpen)}>?</button>
      <button type="button" class="close" aria-label="Close the notice column" title="Close (Esc): what waits stays in the queue"
        aria-keyshortcuts="Escape" data-testid="notice-column-close" data-panel-close onclick={closeColumn}>{'×'}</button>
    </header>
    {#if helpOpen}
      <dl class="keys" data-testid="notice-column-keys" aria-label="Keyboard keys">
        {#each PANEL_BINDINGS as b (b.keys)}<dt><kbd>{b.keys}</kbd></dt><dd>{b.description}</dd>{/each}
      </dl>
    {/if}
    <p class="sr-only" role="status" aria-live="polite">{announcement}</p>
    {#if caughtUp && !undelivered}
      <p class="caught-up" role="status" data-testid="notice-column-caught-up">&#x2713; All caught up</p>
    {/if}

    {#if status !== 'live' && status !== 'waiting'}
      <p class="gone" role="status" data-testid="notice-column-gone">{status === 'missing' ? `This notice is no longer posted on ${hostLabelOf(ref.hostKey)}.` : GONE_WORD[status]}</p>
    {:else if status === 'waiting'}
      <p class="gone" role="status" data-testid="notice-column-waiting">Waiting for {hostLabelOf(ref.hostKey)} to list its notices…</p>
    {/if}
    {#if error}<p class="err" role="alert">{error}</p>{/if}

    {#if shown}
      <PostCard post={shown} live={status === 'live'} {overlays} onError={report}
        onDismissed={() => afterDismiss(shown)} onMarkRead={markReadAndNext} />
    {/if}
    <QuestionChanged {hold} />
  </aside>
{/if}

<style>
  .notice-column:focus {
    outline: none;
  }
  .notice-column :global(button:focus-visible) {
    outline: 2px solid var(--focus-ring, var(--accent));
    outline-offset: 2px;
  }
  kbd {
    font-family: var(--font-mono);
    font-size: calc(10 * var(--px));
    border: 1px solid var(--border);
    border-radius: 3px;
    padding: 0 3px;
  }
  .keys {
    display: grid;
    grid-template-columns: max-content 1fr;
    gap: 3px 10px;
    margin: 0;
    padding: 8px 14px;
    border-bottom: 1px solid var(--border);
    font-size: calc(12 * var(--px));
  }
  .keys dd {
    margin: 0;
    color: var(--text-muted);
  }
  .caught-up {
    margin: 0;
    padding: 6px 14px;
    font-weight: 600;
  }
  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0 0 0 0);
    white-space: nowrap;
  }
  .notice-column {
    position: relative;
    flex-shrink: 0;
    max-width: 70%;
    min-width: 0;
    height: 100%;
    display: flex;
    flex-direction: column;
    border-left: 1px solid var(--border);
    background: var(--surface-base);
    font-size: var(--fs-meta);
  }
  .resize-handle {
    position: absolute;
    left: -3px;
    top: 0;
    bottom: 0;
    width: 6px;
    cursor: col-resize;
    touch-action: none;
    z-index: 2;
  }
  /* Above the tiles (NoticeFrame stacks the two): full width, as high as its content up to the
     max-height it is given. It comes after the tiles in the document in both places, so nothing is moved. */
  .notice-column[data-placement='top'] {
    order: -1;
    max-width: none;
    height: auto;
    border-left: none;
    border-bottom: 1px solid var(--border);
  }
  [data-placement='top'] > .resize-handle {
    left: 0;
    right: 0;
    top: auto;
    bottom: -3px;
    width: auto;
    height: 6px;
    cursor: row-resize;
  }
  /* The key list must not push the question out of a panel this low. */
  [data-placement='top'] > .keys {
    flex: none;
    max-height: 96px;
    overflow: auto;
  }
  /* Too low for its fixed rows and a question: everything in the post scrolls together. */
  .notice-column[data-tight] :global(.post-card) {
    overflow: auto;
  }
  .notice-column[data-tight] :global(.post-card > .scroll) {
    flex: none;
    overflow: visible;
  }
  .resize-handle:hover,
  .resize-handle:focus-visible,
  .resizing .resize-handle {
    background: var(--accent-blue);
    opacity: 0.6;
    outline: none;
  }
  header {
    display: flex;
    align-items: baseline;
    gap: 8px;
    padding: 6px 10px;
    border-bottom: 1px solid var(--border);
    min-width: 0;
  }
  .kind {
    flex: none;
    color: var(--text-muted);
  }
  .kind.warn {
    color: var(--accent-yellow);
  }
  .project {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--text-primary);
    font-weight: 600;
  }
  .grow {
    flex: 1;
  }
  .gone,
  .err {
    margin: 0;
    padding: 6px 10px;
    border-bottom: 1px solid var(--border);
  }
  .gone {
    color: var(--text-muted);
    background: var(--bg-secondary);
  }
  .err {
    color: var(--accent-red);
  }
  .nav {
    display: inline-flex;
    align-items: baseline;
    gap: 2px;
    flex: none;
  }
  .count {
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }
  .step {
    font-size: calc(14 * var(--px));
  }
  /* A labelled pill, not a glyph: it must never be taken for the × at the end of the row. */
  .mark-read {
    flex: none;
    border: 1px solid var(--border);
    border-radius: 10px;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    padding: 0 8px;
    cursor: pointer;
  }
  .mark-read:hover {
    border-color: var(--accent-blue);
  }
  .link,
  .close {
    border: none;
    background: transparent;
    color: var(--accent-blue);
    font: inherit;
    cursor: pointer;
    padding: 0 2px;
  }
  .close {
    color: var(--text-muted);
    font-size: calc(15 * var(--px));
  }
</style>
