/**
 * Which desktops are blocked waiting on the user, and the OS-level signal that goes with it.
 *
 * An agent that asks a question and gets no answer is stalled work the user cannot see: the
 * prompt is inside one desktop's overlay, and if that desktop is not the visible tab — or the
 * window is not focused — nothing on screen says so. The agent simply sits there. This is the
 * same class of problem as a detached desktop still running work nobody can reach, and it wants
 * the same answer: surface it where the user is actually looking.
 *
 * Deliberately keyed by desktop and NOT by agent session. The tab is what the user clicks, so
 * the tab is what has to flash; a desktop with two agents both waiting is still one tab, and one
 * flash. `source` records what raised it so a second raise from the same source is idempotent
 * and cannot leave a stuck flasher behind when only one of two prompts is answered.
 *
 * Two facts are kept apart, because they answer different questions:
 *
 *   - `pending` — which sources are still blocked. Set by `request`, cleared by `clear` when the
 *     source stops waiting. This is the agent's state and nothing the user does changes it.
 *   - `waiting` — which desktops are currently LIT. Derived from pending and visibility: a
 *     pending source lights its desktop whenever that desktop is not the one being looked at
 *     (another tab is open, or the window is not focused), and is put down when the user looks.
 *
 * So the indicator never flashes the tab the user is staring at — which would train them to
 * ignore it, and could never clear since clearing is keyed on looking — but a prompt that is
 * still pending when they switch tabs or alt-tab away comes back up. Looking is not answering:
 * a prompt seen once and then forgotten behind another tab is exactly the stalled work this
 * exists to surface. The earlier version recorded "seen" as a permanent decision per trigger,
 * which made one glance silence a prompt for good.
 */
import { send } from '$lib/stores/messages';
import { settingsStore } from '$lib/stores/settings.svelte';
import { playAttentionChime } from '$lib/utils/attention-sound';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { attentionTitle, type AttentionKind } from '$lib/utils/attention-message';
import type { NotificationOrigin } from '$lib/types/notification-types';

export interface AttentionRequest {
  /** What is waiting. One entry per agent session, whatever kind of input it wants. */
  source: string;
  /** Short human-readable reason, used for the OS notification body. */
  reason: string;
  since: number;
  kind: AttentionKind;
}

interface PendingSource {
  reason: string;
  desktopName?: string;
  /**
   * Does this source survive being looked at?
   *
   * A source that is genuinely BLOCKED — a permission prompt, a process waiting on stdin — is
   * durable: looking puts the light down but the block is still there, so it comes back the next
   * time the user looks away. That is the whole point of the pending map.
   *
   * A source that merely finished — an idle agent waiting for your next prompt — is not. It is
   * news exactly once. Made durable it would relight on every departure from its desktop for the
   * rest of the session, and since nothing ever "answers" an idle agent, nothing would clear it:
   * a permanent OS flash attached to a chat with no question in it.
   */
  durable: boolean;
  /** What happened, which decides the headline. */
  kind: AttentionKind;
}

export interface AttentionOptions {
  desktopName?: string;
  /** Default true. See PendingSource.durable. */
  durable?: boolean;
  /** Default: `needs-input` when durable, `finished` when not. */
  kind?: AttentionKind;
  /** The caller already put this in the notification drawer (a backend notification), so don't add it twice. */
  logged?: boolean;
  /**
   * What on the desktop is waiting — a daemon process, a desktop process — so the drawer entry
   * this records can go to the pane, not only the tab. The desktop is always added.
   */
  origin?: Omit<NotificationOrigin, 'desktopId'>;
}

function createAttentionStore() {
  /** desktopId → the sources currently LIT on that desktop. What the tab renders. */
  let waiting = $state<Record<string, AttentionRequest[]>>({});

  /**
   * desktopId → source → what it is waiting for. Every source still blocked, lit or not.
   *
   * Plain data, not `$state`: nothing renders from it, and the calling effects must not gain it
   * as a dependency — `request` is called from component effects that already re-run on the
   * chat's own state, and visibility changes are delivered by `noteActiveDesktop` /
   * `noteWindowFocus` instead of by re-running those effects.
   */
  const pending = new Map<string, Map<string, PendingSource>>();

  /**
   * The window's own focus, tracked here rather than asked for at raise time: the OS-level
   * signals (taskbar flash, tray notification) are for when the user is NOT looking at the app,
   * and "looking" is the open tab AND a focused window. The tab flasher covers the
   * "focused, wrong tab" case; the OS signal covers "right tab, wrong application".
   */
  let windowFocused = $state<boolean>(true);

  /** The open tab, as told by `noteActiveDesktop`. The other half of "looking". */
  let activeDesktopId: string | null = null;

  function isLookingAt(desktopId: string): boolean {
    return windowFocused && activeDesktopId === desktopId;
  }

  function isWaiting(desktopId: string): boolean {
    return (waiting[desktopId]?.length ?? 0) > 0;
  }

  /** Lights one pending source on its desktop. Idempotent per (desktop, source); true if it lit. */
  function light(desktopId: string, source: string, entry: PendingSource): boolean {
    const existing = waiting[desktopId] ?? [];
    if (existing.some((r) => r.source === source)) return false;

    waiting = {
      ...waiting,
      [desktopId]: [...existing, { source, reason: entry.reason, since: Date.now(), kind: entry.kind }]
    };

    // The OS half is the host's job — it owns the window handle and the notification API.
    // Sent even when focused so the host can decide; the host suppresses rather than the
    // caller, because only the host knows the real window state at delivery time.
    send('attention:request', {
      desktopId,
      source,
      title: attentionTitle(entry.kind, entry.desktopName),
      body: entry.reason,
      windowFocused
    });

    // Only reached when the user is not looking at this desktop (`request` and `relight` are the
    // callers), which is exactly when a sound is useful rather than a nuisance.
    if (settingsStore.attentionSound) playAttentionChime();
    return true;
  }

  /** Lights every pending source on a desktop the user has just stopped looking at. */
  function relight(desktopId: string) {
    const sources = pending.get(desktopId);
    if (!sources) return;
    for (const [source, entry] of sources) light(desktopId, source, entry);
  }

  /**
   * A source is blocked on the user. Idempotent per (desktop, source): an agent that re-sends a
   * permission request must not stack up two entries that then need two clears.
   *
   * Lights the desktop unless the user is looking at it right now; a request made while they
   * look is still remembered as pending, so it lights up the moment they look away.
   */
  function request(
    desktopId: string,
    source: string,
    reason: string,
    opts: AttentionOptions = {}
  ) {
    if (!desktopId || !source) return;

    const durable = opts.durable ?? true;
    const entry: PendingSource = {
      reason,
      desktopName: opts.desktopName,
      durable,
      kind: opts.kind ?? (durable ? 'needs-input' : 'finished')
    };

    // The same source with different news (a chat that was waiting has now finished) is a new
    // signal, not a repeat: take down the old light so the new one is shown and told.
    const prior = pending.get(desktopId)?.get(source);
    if (prior && prior.kind !== entry.kind) {
      const lit = waiting[desktopId];
      if (lit?.some((r) => r.source === source)) {
        waiting = { ...waiting, [desktopId]: lit.filter((r) => r.source !== source) };
      }
    }

    // Already being watched: the desktop is the open tab AND the window has focus, so the user
    // can see the prompt (or the finished turn) with their own eyes. Flashing the tab they are
    // looking at is the fastest way to teach someone to ignore the indicator.
    if (isLookingAt(desktopId)) {
      // A non-durable source raised while the user is looking has already been delivered by the
      // screen itself. Recording it would make the next tab switch light it as if it were news.
      if (!entry.durable) {
        dropPending(desktopId, source);
        return;
      }
      putPending(desktopId, source, entry);
      return;
    }

    putPending(desktopId, source, entry);
    // The drawer keeps what the user was told while not looking, so a missed OS notification can
    // still be found. Only a fresh light: a relight is the same news again, and a request made
    // while the user looks was delivered by the screen itself.
    if (light(desktopId, source, entry) && !opts.logged) {
      notificationStore.record(attentionTitle(entry.kind, entry.desktopName), reason, {
        severity: entry.kind === 'needs-input' ? 'warning' : 'info',
        demand: entry.kind === 'needs-input' ? 'Blocked' : 'Outcome',
        origin: { ...opts.origin, desktopId }
      });
    }
  }

  function putPending(desktopId: string, source: string, entry: PendingSource) {
    let sources = pending.get(desktopId);
    if (!sources) {
      sources = new Map();
      pending.set(desktopId, sources);
    }
    sources.set(source, entry);
  }

  function dropPending(desktopId: string, source: string) {
    const sources = pending.get(desktopId);
    if (!sources) return;
    sources.delete(source);
    if (sources.size === 0) pending.delete(desktopId);
  }

  /**
   * One source stopped waiting — the prompt was answered, the turn resumed. The desktop stays
   * lit while any other source still waits.
   */
  function clear(desktopId: string, source: string) {
    dropPending(desktopId, source);

    const existing = waiting[desktopId];
    if (!existing?.length) return;

    const remaining = existing.filter((r) => r.source !== source);
    waiting = { ...waiting, [desktopId]: remaining };
    if (remaining.length === 0) settleIfQuiet();
  }

  /**
   * The user looked at the desktop, so the flashing has done its job — whether or not they
   * answered. An indicator that outlives the look is one the user learns to ignore.
   *
   * Only the light goes down for a DURABLE source: a block the user has not acted on comes back
   * the next time this desktop stops being the one they are looking at (see `noteActiveDesktop` /
   * `noteWindowFocus`). A non-durable source is retired here — being looked at is the only
   * acknowledgement an "it finished" signal ever gets.
   */
  function clearDesktop(desktopId: string) {
    const sources = pending.get(desktopId);
    if (sources) {
      for (const [source, entry] of sources) {
        if (!entry.durable) sources.delete(source);
      }
      if (sources.size === 0) pending.delete(desktopId);
    }

    if (!isWaiting(desktopId)) return;
    waiting = { ...waiting, [desktopId]: [] };
    settleIfQuiet();
  }

  /**
   * The desktop is gone — shut down, not detached. Nothing on it can wait on the user any more,
   * so both its light and its pending sources go, or a forgotten desktop keeps the taskbar
   * flashing for a prompt nobody can reach.
   */
  function forgetDesktop(desktopId: string) {
    pending.delete(desktopId);
    if (desktopId in waiting) {
      const { [desktopId]: _gone, ...rest } = waiting;
      waiting = rest;
    }
    if (activeDesktopId === desktopId) activeDesktopId = null;
    settleIfQuiet();
  }

  /** Stops the taskbar flash once nothing anywhere is waiting. */
  function settleIfQuiet() {
    if (Object.values(waiting).every((v) => v.length === 0)) send('attention:clear', {});
  }

  /**
   * The open tab changed. The one now open is cleared — the user is looking straight at it — and
   * the one they left is re-lit if anything on it is still pending: a prompt they glanced at and
   * then switched away from is still a prompt nobody has answered.
   */
  function noteActiveDesktop(desktopId: string | null) {
    const previous = activeDesktopId;
    activeDesktopId = desktopId;
    if (previous && previous !== desktopId) relight(previous);
    if (desktopId && windowFocused) clearDesktop(desktopId);
  }

  /**
   * Window focus changed. On regaining focus the ACTIVE desktop is cleared, because the user is
   * now looking straight at it — without this, a desktop lit while the app was in the background
   * would keep flashing forever: clearing is otherwise driven by activating a tab, and the tab
   * they are looking at is already active so no activation ever fires. On losing focus every
   * desktop with something pending is re-lit, the open tab included — nothing in the window is
   * being looked at any more.
   */
  function noteWindowFocus(focused: boolean, activeDesktop?: string | null) {
    windowFocused = focused;
    if (focused) {
      if (activeDesktop) clearDesktop(activeDesktop);
      return;
    }
    for (const desktopId of pending.keys()) relight(desktopId);
  }

  return {
    get anyWaiting() {
      return Object.values(waiting).some((v) => v.length > 0);
    },
    isWaiting,
    /**
     * How loud a desktop's light should be: `needs-input` while anything lit there is blocked on
     * the user, `news` when everything lit is only telling them something (finished, a notice), else
     * null. A finished turn must not look like a question nobody has answered.
     */
    urgencyFor(desktopId: string): 'needs-input' | 'news' | null {
      const lit = waiting[desktopId];
      if (!lit?.length) return null;
      return lit.some((r) => r.kind === 'needs-input') ? 'needs-input' : 'news';
    },
    reasonsFor: (desktopId: string) => waiting[desktopId] ?? [],
    request,
    clear,
    clearDesktop,
    forgetDesktop,
    noteActiveDesktop,
    noteWindowFocus,
    /** Test seam: forget everything, pending sources included. */
    reset() {
      waiting = {};
      pending.clear();
      activeDesktopId = null;
      windowFocused = true;
    }
  };
}

export const attentionStore = createAttentionStore();
