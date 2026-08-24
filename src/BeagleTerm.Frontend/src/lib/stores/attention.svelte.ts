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
 */
import { send } from '$lib/stores/messages';

export interface AttentionRequest {
  /** What is waiting. One entry per agent session, whatever kind of input it wants. */
  source: string;
  /** Short human-readable reason, used for the OS notification body. */
  reason: string;
  since: number;
}

function createAttentionStore() {
  /** desktopId → the sources currently waiting on that desktop. */
  let waiting = $state<Record<string, AttentionRequest[]>>({});

  /**
   * The window's own focus, tracked here rather than asked for at raise time: the OS-level
   * signals (taskbar flash, tray notification) are for when the user is NOT looking at the app.
   * Raising them while the window is focused turns a useful alert into noise — the tab flasher
   * already covers the "focused, wrong tab" case.
   */
  let windowFocused = $state<boolean>(true);

  function isWaiting(desktopId: string): boolean {
    return (waiting[desktopId]?.length ?? 0) > 0;
  }

  /**
   * Raise attention for a desktop. Idempotent per (desktop, source): an agent that re-sends a
   * permission request must not stack up two entries that then need two clears.
   */
  function request(
    desktopId: string,
    source: string,
    reason: string,
    opts: { visible?: boolean; desktopName?: string } = {}
  ) {
    if (!desktopId || !source) return;

    // Already being watched: the desktop is the open tab AND the window has focus, so the user
    // can see the prompt (or the finished turn) with their own eyes. Flashing the tab they are
    // looking at is the fastest way to teach someone to ignore the indicator — and it would
    // never clear, because clearing is keyed on activating a tab that is already active.
    if (opts.visible && windowFocused) return;

    const existing = waiting[desktopId] ?? [];
    if (existing.some((r) => r.source === source)) return;

    waiting = { ...waiting, [desktopId]: [...existing, { source, reason, since: Date.now() }] };

    // The OS half is the host's job — it owns the window handle and the notification API.
    // Sent even when focused so the host can decide; the host suppresses rather than the
    // caller, because only the host knows the real window state at delivery time.
    send('attention:request', {
      desktopId,
      source,
      title: opts.desktopName ? `${opts.desktopName} needs input` : 'An agent needs input',
      body: reason,
      windowFocused
    });
  }

  /** One source stopped waiting. The desktop stays lit while any other source still waits. */
  function clear(desktopId: string, source: string) {
    const existing = waiting[desktopId];
    if (!existing?.length) return;

    const remaining = existing.filter((r) => r.source !== source);
    waiting = { ...waiting, [desktopId]: remaining };
    if (remaining.length === 0) settleIfQuiet();
  }

  /**
   * The user looked at the desktop, so the flashing has done its job — whether or not they
   * answered. An indicator that outlives the look is one the user learns to ignore.
   */
  function clearDesktop(desktopId: string) {
    if (!isWaiting(desktopId)) return;
    waiting = { ...waiting, [desktopId]: [] };
    settleIfQuiet();
  }

  /** Stops the taskbar flash once nothing anywhere is waiting. */
  function settleIfQuiet() {
    if (Object.values(waiting).every((v) => v.length === 0)) send('attention:clear', {});
  }

  /**
   * Window focus changed. On regaining focus the ACTIVE desktop is cleared, because the user is
   * now looking straight at it — without this, a desktop lit while the app was in the background
   * would keep flashing forever: clearing is otherwise driven by activating a tab, and the tab
   * they are looking at is already active so no activation ever fires.
   */
  function noteWindowFocus(focused: boolean, activeDesktopId?: string | null) {
    windowFocused = focused;
    if (focused && activeDesktopId) clearDesktop(activeDesktopId);
  }

  return {
    get anyWaiting() {
      return Object.values(waiting).some((v) => v.length > 0);
    },
    isWaiting,
    reasonsFor: (desktopId: string) => waiting[desktopId] ?? [],
    request,
    clear,
    clearDesktop,
    noteWindowFocus
  };
}

export const attentionStore = createAttentionStore();
