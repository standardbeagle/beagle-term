<script lang="ts">
  /**
   * The window's one panel for what asks and what is to be read: questions, cards and pages of every terminal and host. The list on
   * top holds them all (`utils/panel-items.ts`), the chosen one is below it. It sits on the right of the desktops at full height, or
   * is a sheet over them where the room is narrow (`placement`, decided by NoticeFrame), or popped out over the
   * window: moved by its top, resized at every edge, by pointer, touch or arrow keys, always whole inside the window
   * (`utils/floating-rect.ts`). Not a modal: the terminals stay usable beside it.
   *
   * It is as wide as what it shows would like, until the user drags its edge. It has one scrollbar: the post scrolls inside it, a
   * page as high as its content with it, and the buttons stay below. Moving between the places changes attributes and
   * styles only, never an element: what is being typed stays, and so does a page and where it was scrolled to.
   *
   * What is no post is drawn by the renderer its source has: a surface of a host from before posts (SurfaceCard), and the way to a
   * question that is asked in a dialog or at a terminal's own prompt.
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
   * `questions.svelte.ts`), else the next thing to read, and Skip moves on without answering. None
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
   * S to skip, J/K and ↑/↓ through the list, Home/End, R to mark read, D to dismiss a
   * notice, Esc to close the column (as its ×: it never answers or dismisses), ? for the list.
   */
  import { tick, untrack } from 'svelte';
  import { notices, posts, inQueue, asks, putsQuestion, type NoticeGoneReason, type Post } from '$lib/stores/posts.svelte';
  import { errandWaits, onlyInforms } from '$lib/stores/post-model';
  import { questionsStore } from '$lib/stores/questions.svelte';
  import { surfaces } from '$lib/stores/surfaces.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { railStore } from '$lib/stores/rail.svelte';
  import { optionsIn, PANEL_BINDINGS } from '$lib/utils/panel-keys';
  import { askedAs, createQuestionHold, ownActs, surfaceAskedAs } from '$lib/utils/question-hold.svelte';
  import QuestionChanged from '$lib/components/QuestionChanged.svelte';
  import PostCard from '$lib/components/posts/PostCard.svelte';
  import SurfaceCard from '$lib/components/surfaces/SurfaceCard.svelte';
  import PanelActs from '$lib/components/posts/PanelActs.svelte';
  import PanelList from '$lib/components/notice-column/PanelList.svelte';
  import PanelEdges from '$lib/components/notice-column/PanelEdges.svelte';
  import AskedElsewhere from '$lib/components/notice-column/AskedElsewhere.svelte';
  import { createPanelPlace } from '$lib/components/notice-column/panel-place.svelte';
  import { actOnPanelKey } from '$lib/components/notice-column/panel-key-acts';
  import { given } from '$lib/stores/given.svelte';
  import {
    noticeColumn, NOTICE_COLUMN_MIN_WIDTH, postItemKey, surfaceItemKey
  } from '$lib/stores/notice-column.svelte';
  import type { Area, NoticePlacement } from '$lib/utils/notice-placement';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { isRowOf } from '$lib/utils/needs-you';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { noticeHeadline } from '$lib/utils/notice-acts';
  import { sayLater } from '$lib/utils/say-later';
  import { ACCEPTED_MS, acceptedWord } from '$lib/utils/post-answer';
  import { questionKeys, questionTakingOver } from '$lib/utils/post-placement';
  import { panelItems, wantsUser, type PanelItem } from '$lib/utils/panel-items';
  import { restoreFocusReturn } from '$lib/utils/focus-return';
  import { closePanel } from '$lib/utils/panel-close';
  import { isTakenOut, SIDE_PANEL, shownTabKey, takeOutShown } from '$lib/stores/pane-tab-peel';
  import { processDrag } from '$lib/stores/process-drag-live';

  interface Props {
    /** Beside the desktops or over them, while it is not popped out. */
    placement?: NoticePlacement;
    /** The area it shares with the tiles, once measured. */
    area?: Area | null;
    /** The user took the resize handle, or let it go. */
    onResizing?: (dragging: boolean) => void;
    /** Brings the work forward after going to a terminal that asks. */
    onFocusWork?: (opts?: { executionId?: string }) => void;
  }

  let { placement = 'side', area = null, onResizing = () => {}, onFocusWork }: Props = $props();

  const questions = questionsStore();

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

  const ref = $derived(noticeColumn.ref);
  const held = $derived(ref ? notices.find(ref.hostKey, ref.noticeId) : undefined);
  /** In the queue: a post that asked and was closed is still held (the record), but it left the queue. */
  const live = $derived(held && inQueue(held) ? held : undefined);
  const gone = $derived(ref && !held ? notices.gone(ref.hostKey, ref.noticeId) : undefined);
  const shown = $derived(held ?? gone?.notice);
  /** The item shown when it is no post: the question it is, and the surface it is drawn from. */
  const other = $derived(noticeColumn.otherKey ? questions.items.find((q) => q.key === noticeColumn.otherKey) : undefined);
  /** The card of a surface without a post: its buttons are drawn in the row under it. */
  let surfaceCard = $state<ReturnType<typeof SurfaceCard> | null>(null);
  const otherSurface = $derived(noticeColumn.otherKey ? surfaces.all.find((s) => surfaceItemKey(s) === noticeColumn.otherKey) : undefined);
  /** `live`, a reason it left, `missing` (its host listed without it) or `waiting` (host not heard yet). */
  const status = $derived<'live' | 'waiting' | 'missing' | NoticeGoneReason>(
    live || (!ref && (other || otherSurface)) ? 'live'
      : held ? (held.state === 'withdrawn' ? 'withdrawn' : 'dismissed')
      : gone ? gone.reason : !ref || notices.listed(ref.hostKey) ? 'missing' : 'waiting'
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
    const at = noticeColumn.shownKey;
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
      // One the user has in a pane of its own asks there: going to it would change the desktop under them.
      const next = questionTakingOver(current, questions.filter((p) => !isTakenOut(p)), known);
      // One that asked until this moment is followed by the round (below), which knows what was skipped.
      if (next && wasAsking !== noticeColumn.shownKey) {
        hold.replaced(!caughtUp && !!current && ownActs.has(askedAs(current)), false);
        openPost(next);
      }
    });
  });

  let error = $state<string | null>(null);

  // --- The next question, Skip, and the keys -------------------------------------------------
  /** What is on screen asks and can still be answered: its key, and what it is to someone about to press. */
  const askingKey = $derived(live?.answerable ? postItemKey(live) : other?.key ?? null);
  const shownAs = $derived(live ? askedAs(live) : otherSurface ? surfaceAskedAs(otherSurface) : other?.key ?? '');
  /** It puts a question. A message that wants something done and takes a reply is one to read: Mark read, not Skip. */
  const asking = $derived(live ? putsQuestion(live) : askingKey !== null);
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
  /** The keyboard was in the panel last: a button that goes, or is disabled while its answer is on the way, leaves it nowhere. */
  let keyboardHere = false;
  $effect(() => {
    const follow = (e: Event) => { keyboardHere = !!columnEl?.contains(e.target as Node); };
    for (const type of ['focusin', 'pointerdown']) document.addEventListener(type, follow, true);
    return () => { for (const type of ['focusin', 'pointerdown']) document.removeEventListener(type, follow, true); };
  });

  function openItem(i: Pick<PanelItem, 'key'> & { post?: Post }) {
    if (!(i.post ? noticeColumn.open(i.post) : noticeColumn.openOther(i.key))) return false;
    // The keyboard follows into the next one when it was in the panel.
    if (keyboardHere && (columnEl?.contains(document.activeElement) || document.activeElement === document.body)) {
      void tick().then(focusFirstIn);
    }
    return true;
  }
  const openPost = (p: Post) => openItem({ key: postItemKey(p), post: p });

  function focusFirstIn() {
    if (!columnEl) return;
    // Never on what puts the item away (Mark read, Dismiss): an Enter meant for something else would do it.
    const first = optionsIn(columnEl).find((o) => !(o as HTMLButtonElement).disabled)
      ?? columnEl.querySelector<HTMLElement>(['textarea', '.fields input', '.fields select', '.acts button:not(.link)', '.plain button']
        .map((s) => `.item ${s}:not([disabled])`).join(', '))
      ?? columnEl.querySelector<HTMLElement>('[data-testid="post-card"]');
    (first ?? columnEl).focus();
  }

  // The user asked for what is shown: into a question's first option; to the top of what is to be read, where no key acts on it.
  $effect(() => {
    void noticeColumn.entered;
    if (!columnEl || !noticeColumn.takeEntry()) return;
    hold.chosen();
    void tick().then(() => {
      if (untrack(() => asking)) focusFirstIn();
      else (columnEl?.querySelector<HTMLElement>('[data-testid="post-card"]') ?? columnEl)?.focus();
    });
  });

  /**
   * The next active question after `key`, opened here. `asker`: the terminal whose question was just answered. Its own row stays a
   * moment longer, until its program goes on, and is no next question.
   */
  function advance(key: string, { skip = false, asker = null as string | null } = {}): boolean {
    const next = questions.nextAfter(key, { skip,
      only: (q) => !isOut(q.kind === 'post' ? { key: q.key, post: q.post } : { key: q.key }) && !(asker && isRowOf(q, asker, (id) => desktopStore.locateDaemonProcessPane(id))) });
    if (!next || next.key === key) return false;
    openItem(next.kind === 'post' ? { key: next.key, post: next.post } : { key: next.key });
    return true;
  }

  /** The next thing in the list that asks nothing and is still to be read. */
  const isOut = (i: { key: string; post?: Post }) => isTakenOut(i.post ?? i.key);
  const toRead = (after: string) => items.find((i) => i.key !== after && !i.asks && wantsUser(i) && !isOut(i));

  // The question on screen was answered or dismissed (here, or anywhere else): the next one opens.
  let wasAsking: string | null = null;
  let wasAskedAs = '';
  let wasAsker: string | null = null;
  /** The item whose answer was seen on its way: one opened again from the Inbox never asked here. */
  let wasOnItsWay: string | null = null;
  $effect(() => {
    const key = askingKey;
    const as = shownAs;
    const at = noticeColumn.shownKey;
    const missing = !ref && status === 'missing';
    const waits = undelivered;
    const asker = shown?.from.processId ?? otherSurface?.ownerProcessId ?? null;
    const says = confirming;
    untrack(() => {
      if (says) return;
      // Once it no longer asks, who asked is not read again: its terminal may be gone.
      if (key || wasAsking !== at) wasAsker = asker;
      if (key) {
        wasAsking = key;
        wasAskedAs = as;
        wasOnItsWay = null;
        caughtUp = false;
        return;
      }
      const arrived = !waits && !!at && wasOnItsWay === at && !caughtUp;
      wasOnItsWay = waits ? at : null;
      if (at && (wasAsking === at || arrived)) {
        const from = at;
        wasAsking = null;
        // An answer that arrived for a question opened again is nobody's press here.
        const here = !arrived && ownActs.has(wasAskedAs);
        // Nothing may take its place, but what is under the pointer has changed all the same.
        hold.replaced(here, false);
        if (!advance(from, { asker: wasAsker })) {
          // No question left: what is next to read in the list, else nothing is waiting and the column goes.
          // An answer that waits for its computer stays on screen: something to read does not take its place.
          const next = waits ? undefined : toRead(from);
          if (next) {
            hold.replaced(here);
            openItem(next);
            announcement = 'Answered';
            return;
          }
          caughtUp = true;
          caughtUpAt = at;
          announcement = waits || questions.count ? 'Answered' : 'All caught up';
        } else {
          hold.replaced(here);
          announcement = `Answered, ${questions.count} left`;
        }
      } else {
        wasAsking = null;
        // A surface that asked nothing and was taken away: nothing of it is left to show.
        if (missing && !caughtUp && at && !advance(at)) close();
      }
    });
  });

  // Restored for a post its host no longer has: there is nothing of it to read, so whatever waits, now or later, takes its place.
  // All of it is read on every run: opening another item runs this effect again inside itself, and one that then read less would break
  // the run around it.
  $effect(() => {
    const isPost = !!ref;
    const missing = status === 'missing';
    const waiting = questions.count;
    if (!isPost || !missing || !waiting) return;
    untrack(() => {
      hold.replaced(false, false);
      advance(noticeColumn.shownKey!);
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
      const next = from ? following(from) : undefined;
      if (!next) return close();
      hold.replaced(false, false);
      openItem(next);
    }, ACCEPTED_MS);
    return () => clearTimeout(t);
  });

  // Nothing left: say so, briefly, then go. Anything opened meanwhile keeps the column.
  $effect(() => {
    const at = noticeColumn.shownKey;
    if (!caughtUp) return;
    if (at !== caughtUpAt) {
      caughtUp = false;
      return;
    }
    if (undelivered) return;
    const t = setTimeout(() => {
      // What was to be read had to wait for the answer to arrive.
      const next = at ? toRead(at) : undefined;
      if (!next) return close();
      hold.replaced(false);
      openItem(next);
    }, CAUGHT_UP_MS);
    return () => clearTimeout(t);
  });

  function skip() {
    if (!askingKey) return;
    if (!advance(askingKey, { skip: true })) railStore.say('Nothing else is waiting: this is the only question');
    else announcement = 'Skipped';
  }

  /** What was shown here since the panel opened: read or answered, it keeps its place in the list until the panel closes. */
  let visited = $state<ReadonlySet<string>>(new Set());
  $effect(() => {
    const key = noticeColumn.shownKey;
    if (key && !untrack(() => visited.has(key))) visited = new Set([...untrack(() => visited), key]);
  });
  const items = $derived(panelItems(questions.items, notices.all, (key) => visited.has(key), noticeColumn.shownKey));
  /** What was in the list when the panel opened: anything else came since, and says so until it is looked at. */
  const before = new Set(untrack(() => items).map((i) => i.key));
  const isNew = (key: string) => !before.has(key) && !visited.has(key);

  function stepPanel(to: 'next' | 'prev' | 'first' | 'last') {
    const here = items.filter((i) => i.key === noticeColumn.shownKey || !isOut(i));
    if (!here.length) return;
    const from = Math.max(0, here.findIndex((i) => i.key === noticeColumn.shownKey));
    const i = to === 'first' ? 0 : to === 'last' ? here.length - 1 : (from + (to === 'next' ? 1 : -1) + here.length) % here.length;
    openItem(here[i]);
  }

  /** Where what is shown is in the list, for "1 of 3"; -1 when it is not in it. */
  const at = $derived(items.findIndex((i) => i.key === noticeColumn.shownKey));

  /** Chosen in the list: it opens, read, and the keyboard goes into it. */
  function choose(i: PanelItem) {
    listOpen = false;
    const here = openItem(i);
    if (i.kind === 'post') void posts.markRead([i.post]).then(reportAbout(i.key, noticeHeadline(i.post), report));
    if (here) noticeColumn.enter();
    // It is in a pane of its own, which came to the front under this sheet.
    else if (!popped && placement === 'sheet') noticeColumn.close();
  }

  /** What to go to after `key` was read or dismissed: the next one in the list that still wants the user, else the first. */
  function following(key: string): PanelItem | undefined {
    const wants = (i: PanelItem) => i.key !== key && wantsUser(i) && !isOut(i);
    return items.slice(items.findIndex((i) => i.key === key) + 1).find(wants) ?? items.find(wants);
  }

  /**
   * Mark read and move on: the header's ✓ and the card's Mark read. The next message opens; with none
   * other, the column has nothing left to show and goes.
   */
  function markReadAndNext() {
    const p = live;
    if (!p) return;
    if (!p.cleared || p.snoozedUntil) void posts.clear([p]).then(reportAbout(noticeColumn.shownKey, noticeHeadline(p), report));
    moveOn(p, errandWaits(p) ? 'It still waits for you' : 'Marked read');
  }

  /** `p` was put away or put off: the next message opens; with none other, the column has nothing left to show and goes. */
  function moveOn(p: Post, said: string) {
    hold.replaced(true);
    const next = following(postItemKey(p));
    if (!next) {
      close();
      return;
    }
    openItem(next);
    announcement = said;
  }

  async function dismissShown() {
    // Held across the await: once the dismissal lands, `live` (derived from the store) is gone.
    const p = live;
    if (!p) return;
    const next = following(postItemKey(p));
    const said = reportAbout(noticeColumn.shownKey, noticeHeadline(p), setError);
    const refused = await posts.dismiss([p]);
    if (refused) {
      said(refused);
      return;
    }
    announcement = 'Dismissed';
    if (next) openItem(next);
    else close();
  }

  /** The listed messages that ask nothing and want nothing done. */
  const toDismiss = $derived(items.flatMap((i) => (i.kind === 'post' && !i.asks && onlyInforms(i.post) ? i.post : [])));

  /** The keyboard stays in the panel when the button goes. */
  function dismissAll() {
    listOpen = false;
    posts.dismissAll(toDismiss);
    void tick().then(() => { if (document.activeElement === document.body) columnEl?.focus(); });
  }

  // What is shown went with the others, dismissed here, in the Inbox or in its project's list: what still wants the user opens.
  $effect(() => {
    const p = live;
    if (p && posts.isAway(p)) untrack(() => moveOn(p, posts.dismissedAll?.text ?? 'Dismissed'));
  });

  /** Dismissed (the card's Dismiss, or D): a question's next one is opened by the effect above; a notice's next is the queue's. */
  function afterDismiss(p: Post) {
    // The panel moved on while the dismissal was on its way: it stays where the user took it.
    if (asks(p) || postItemKey(p) !== noticeColumn.shownKey) return;
    hold.replaced(true);
    const next = following(postItemKey(p));
    if (next) openItem(next);
    else close();
  }

  async function dismissSurface() {
    const s = otherSurface;
    if (!s) return;
    const said = reportAbout(noticeColumn.shownKey, s.title || s.id, setError);
    said(await surfaces.dismiss(s));
  }

  function onKey(event: KeyboardEvent) {
    if (!columnEl || (!shown && !other && !otherSurface)) return;
    actOnPanelKey(event, columnEl, { post: shown, asking, dismissible: !!live && !errandWaits(live), hold }, {
      close: () => {
        if (helpOpen) helpOpen = false;
        else closeColumn();
      },
      dismiss: () => void dismissShown(),
      skip,
      markRead: markReadAndNext,
      step: stepPanel,
      help: () => (helpOpen = !helpOpen)
    });
  }

  // A different notice is a fresh start: an error about the last one is not about this one.
  let errorFor = '';
  $effect(() => {
    const id = noticeColumn.shownKey ?? '';
    if (id !== errorFor) {
      errorFor = id;
      error = null;
    }
  });

  const place = createPanelPlace({
    area: () => area,
    placement: () => placement,
    paged: () => paged,
    onResizing: (dragging) => onResizing(dragging)
  });
  const { popOut, startFloatDrag, floatKey, startResize, resizeKey } = place;
  const popped = $derived(place.popped);
  const rect = $derived(place.rect);
  const width = $derived(place.width);

  /**
   * The panel's top is the handle every panel has: what it shows is dragged onto a pane's side, the dock or another desktop, and is a
   * panel like any other there (pane-tab-peel). Let go anywhere else, it stays.
   */
  function dragOut(e: PointerEvent) {
    const desktopId = desktopStore.activeDesktopId;
    if (!desktopId || !shownTabKey() || (e.target as Element).closest('button')) return;
    processDrag.press(e, desktopId, SIDE_PANEL, {
      el: e.currentTarget as HTMLElement,
      label: shown ? noticeHeadline(shown) : otherSurface?.title ?? 'Page',
      resolve: () => takeOutShown()
    });
  }

  /** The whole list, over what is shown. */
  let listOpen = $state(false);
  $effect(() => activityClock.acquire());

  const paged = $derived(items[at]?.paged ?? otherSurface?.kind === 'frame');
  // Moved between its places: the same elements, reflowed. What the user is typing in, or
  // has the keyboard on, stays in view.
  let placedAt: NoticePlacement | 'popped' | null = null;
  $effect(() => {
    const now = popped ? 'popped' : placement;
    const moved = placedAt !== null && placedAt !== now;
    placedAt = now;
    const focused = document.activeElement;
    if (moved && focused && focused !== columnEl && columnEl?.contains(focused)) focused.scrollIntoView?.({ block: 'nearest' });
  });

  /**
   * A refusal about the item that was on screen at the press (`at`): here while it still is, else as a notification
   * that names it, never on the item that took its place.
   */
  const reportAbout = (at: string | null, name: string, said: (refused: string | null) => void) => (refused: string | null) => {
    if (noticeColumn.shownKey === at) said(refused);
    else if (refused) void sayLater(name, refused);
  };
  const setError = (refused: string | null) => { error = refused; };

  function report(refused: string | null) {
    error = refused;
    // Refused after all: the reason stays.
    if (!refused) return;
    confirming = false;
    unpressedAt = null;
  }

  function close() {
    const inside = !!columnEl?.contains(document.activeElement);
    const back = noticeColumn.takeReturn();
    noticeColumn.close();
    if (inside) restoreFocusReturn(back);
  }

  /** The × and Esc: the whole column goes at once. Nothing is lost — what waits stays in the queue. */
  function closeColumn() {
    closePanel({ close });
  }

</script>

<svelte:window onresize={place.measure} />

{#snippet icon(d: string)}
  <svg viewBox="0 0 16 16" width="15" height="15" aria-hidden="true" focusable="false" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round"><path {d} /></svg>
{/snippet}

{#if noticeColumn.isOpen}
  <aside
    class="notice-column"
    class:resizing={place.resizing}
    style:width={rect ? `${rect.width}px` : place.atSide ? `${width}px` : null}
    style:height={rect ? `${rect.height}px` : null}
    style:left={rect ? `${rect.left}px` : null}
    style:top={rect ? `${rect.top}px` : null}
    data-placement={popped ? 'popped' : placement}
    data-tight={place.tight || undefined}
    data-wide-page={place.widePage || undefined}
    aria-label={`Questions and pages: ${shown ? noticeHeadline(shown) : other?.title ?? otherSurface?.title ?? 'nothing open'}`}
    data-testid="notice-column"
    data-notice-id={ref?.noticeId}
    data-item-key={noticeColumn.shownKey}
    data-status={status}
    data-asking={asking || undefined}
    tabindex="-1"
    bind:this={columnEl}
    onkeydown={onKey}
    onclickcapture={(e) => { if ((e.target as Element).closest('.item, .mark-read')) hold.stopClick(e); }}
  >
    <!-- The ARIA window-splitter pattern, as the split panes' handles are. -->
    <!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
    <div
      class="resize-handle"
      role="separator"
      aria-orientation="vertical"
      aria-label="Resize the panel"
      aria-valuemin={NOTICE_COLUMN_MIN_WIDTH}
      aria-valuemax={place.maxWidth}
      aria-valuenow={width}
      title="Drag to resize. Double-click: fit what is shown"
      tabindex="0"
      onpointerdown={startResize}
      onkeydown={resizeKey}
      ondblclick={() => noticeColumn.setWidth(null)}
      hidden={!place.atSide}
    ></div>
    {#if popped}
      <PanelEdges onstart={startFloatDrag} />
    {/if}
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <header class="grab" data-testid="notice-column-top" onpointerdown={(e) => { if (popped) startFloatDrag(e, null, false); else dragOut(e); }}>
      {#if popped}
        <button type="button" class="link grip" data-testid="notice-column-grip" aria-label="Move the panel with the arrow keys"
          title="Drag, or use the arrow keys, to move the panel" onpointerdown={(e) => startFloatDrag(e, null)}
          onkeydown={(e) => floatKey(e, null)}>&#x283F;</button>
      {/if}
      <span class="kind" class:warn={questions.count > 0} data-testid="notice-column-heading">{questions.count ? `Needs you ${questions.count}` : 'To read'}</span>
      {#if questions.skippedCount}<span class="count" data-testid="notice-column-skipped">{questions.skippedCount} skipped</span>{/if}
      <span class="grow"></span>
      {#if shown && ref?.windowKey}
        <button type="button" class="link icon in-rail" aria-label="In rail" title="In rail: show the project's notices there" onclick={() => notices.openPanel(ref.windowKey, ref.noticeId)}>{@render icon('M2.5 3h11v10h-11zM6 3v10M8 6h3.5M8 8.5h3.5')}</button>
      {/if}
      {#if items.length > 1 && at >= 0}
        <span class="nav" role="group" aria-label="Questions and pages">
          <button type="button" class="link step" data-testid="notice-column-prev" aria-label="Previous one" title="Previous one (K)"
            onclick={() => stepPanel('prev')}>&#x2039;</button>
          <span class="count" data-testid="notice-column-count" aria-live="polite">{at + 1} of {items.length}</span>
          <button type="button" class="link step" data-testid="notice-column-next" aria-label="Next one" title="Next one (J)"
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
      {#if ref || otherSurface}
        <button type="button" class="link icon" data-testid="notice-column-take-out" aria-label="To a pane" title="To a pane beside the terminal. Or drag the panel by its top onto a pane, the dock or a desktop"
          onclick={() => takeOutShown(true)}>{@render icon('M2.5 3h11v10h-11zM8 3v10')}</button>
      {/if}
      <button type="button" class="link icon" data-testid="notice-column-pop" data-focus-key="notice-column-pop" aria-label={popped ? 'Put back' : 'Pop out'}
        title={popped ? 'Put back beside the terminals' : 'Pop out over the window, to move and resize it'} onclick={popOut}
        >{@render icon(popped ? 'M2.5 3h11v10h-11zM10 3v10' : 'M9 3h4.5v4.5M13.5 3 8 8.5M6.5 4h-4v9.5H12v-4')}</button>
      <button type="button" class="close" aria-label="Close the panel" title="Close (Esc): nothing is answered; what waits stays"
        aria-keyshortcuts="Escape" data-testid="notice-column-close" data-panel-close onclick={closeColumn}>{'×'}</button>
    </header>
    {#if helpOpen}
      <dl class="keys" data-testid="notice-column-keys" aria-label="Keyboard keys">
        {#each PANEL_BINDINGS as b (b.keys)}<dt><kbd>{b.keys}</kbd></dt><dd>{b.description}</dd>{/each}
      </dl>
    {/if}
    {#if items.length > 1}
      <PanelList {items} {at} {isNew} bind:open={listOpen} oneLine={place.low || (place.narrow && !!paged)} {toDismiss} onchoose={choose} ondismissall={dismissAll} />
    {/if}
    <p class="sr-only" role="status" aria-live="polite" data-testid="notice-column-announce">{announcement}</p>
    {#if caughtUp && !undelivered}
      <p class="caught-up" role="status" data-testid="notice-column-caught-up">&#x2713; {questions.count || (noticeColumn.shownKey && toRead(noticeColumn.shownKey)) ? 'Answered' : 'All caught up'}</p>
    {/if}

    {#if ref && status !== 'live' && status !== 'waiting'}
      <p class="gone" role="status" data-testid="notice-column-gone">{status === 'missing' ? `This notice is no longer posted on ${hostLabelOf(ref.hostKey)}.` : GONE_WORD[status]}</p>
    {:else if ref && status === 'waiting'}
      <p class="gone" role="status" data-testid="notice-column-waiting">Waiting for {hostLabelOf(ref.hostKey)} to list its notices…</p>
    {/if}
    {#if error}<p class="err" role="alert">{error}</p>{/if}

    <div class="item">
      {#if shown}
        {#key `${shown.hostKey}/${shown.id}`}
          <PostCard post={shown} live={status === 'live'} {overlays} onError={report}
            onDismissed={afterDismiss} onMarkRead={markReadAndNext} onSnoozed={() => moveOn(shown, 'Snoozed')} />
        {/key}
      {:else if otherSurface}
        {#key noticeColumn.otherKey}
          <div class="surface-item" data-testid="notice-column-surface">
            <div class="scroll"><SurfaceCard bind:this={surfaceCard} surface={otherSurface} bare ownRow={false} /></div>
            <PanelActs card={surfaceCard}>
              <button type="button" class="link" data-testid="notice-column-dismiss" onclick={() => void dismissSurface()}>Dismiss</button>
            </PanelActs>
          </div>
        {/key}
      {:else if other}
        <AskedElsewhere question={other} {overlays} {onFocusWork} refusal={() => reportAbout(noticeColumn.shownKey, other.title, setError)} />
      {/if}
    </div>
    <QuestionChanged {hold} />
    {#if popped}
      <button type="button" class="corner" data-testid="notice-column-corner" aria-label="Resize the panel with the arrow keys"
        title="Drag, or use the arrow keys, to resize the panel" onpointerdown={(e) => startFloatDrag(e, 'se')}
        onkeydown={(e) => floatKey(e, 'se')}>&#x25E2;</button>
    {/if}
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
    max-width: 100%;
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
    left: -4px;
    top: 0;
    bottom: 0;
    width: 9px;
    cursor: col-resize;
    touch-action: none;
    z-index: 2;
  }
  /* Over the tiles, which keep their size under it: no strip above a terminal, and no resize of one. */
  .notice-column[data-placement='sheet'] {
    position: absolute;
    inset: 0;
    z-index: 40;
    border-left: none;
  }
  /* The tiles keep their box while the edge is dragged (NoticeFrame), so the panel lies over it. */
  .notice-column[data-placement='side'].resizing {
    position: absolute;
    top: 0;
    bottom: 0;
    right: 0;
    z-index: 40;
  }
  /* The same element over the window: under dialogs and messages, over everything else. */
  .notice-column[data-placement='popped'] {
    position: fixed;
    z-index: 800;
    max-width: none;
    border: 1px solid var(--border);
    border-radius: 8px;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }
  .grab {
    cursor: move;
    touch-action: none;
    -webkit-user-select: none;
    user-select: none;
  }
  .grip,
  .corner {
    color: var(--text-muted);
    touch-action: none;
  }
  .grip {
    cursor: move;
  }
  .corner {
    position: absolute;
    right: 0;
    bottom: 0;
    z-index: 3;
    border: none;
    background: transparent;
    font: inherit;
    line-height: 1;
    padding: 2px;
    cursor: nwse-resize;
  }
  @media (pointer: coarse) {
    .grip, .corner { min-width: 36px; min-height: 36px; }
    .resize-handle { left: -10px; width: 24px; }
  }
  /* The whole list is open (PanelList). */
  :global(.list.open) ~ .item {
    visibility: hidden;
    flex: 0 0 0;
    overflow: hidden;
  }
  /* What is shown takes the rest of the panel; a post scrolls inside itself, its buttons in view below. */
  .item {
    flex: 1 1 auto;
    min-height: 0;
    display: flex;
    flex-direction: column;
  }
  .surface-item {
    container-type: inline-size;
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    display: flex;
    flex-direction: column;
  }
  .surface-item > .scroll {
    flex: 1;
    min-height: 80px;
    overflow: auto;
    padding: 10px 14px;
    display: flex;
    flex-direction: column;
  }
  /* Too low for its fixed rows and a question: everything in the post scrolls together. */
  .notice-column[data-tight] :global(:is(.post-card, .surface-item)) {
    overflow: auto;
  }
  .notice-column[data-tight] :global(:is(.post-card, .surface-item) > .scroll) {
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
    container: panel-top / inline-size;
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
    color: var(--tx-needs);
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
  /* In a narrow panel the row stays one line: what can be reached another way goes first. */
  header :is(.link, .kind, .count, .mark-read) {
    white-space: nowrap;
  }
  header .icon {
    align-self: center;
    display: inline-flex;
    flex: none;
    padding: 2px;
  }
  header .count {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  @container panel-top (max-width: 420px) {
    header .in-rail,
    header kbd {
      display: none;
    }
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
