import { describe, it, expect, vi, beforeEach } from 'vitest';

const sent: Array<{ type: string; payload: unknown }> = [];
vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: unknown) => { sent.push({ type, payload }); }
}));

const prefs = { attentionSound: false };
vi.mock('$lib/stores/settings.svelte', () => ({ settingsStore: prefs }));
const chimes = vi.fn();
vi.mock('$lib/utils/attention-sound', () => ({ playAttentionChime: () => chimes() }));

const { attentionStore } = await import('./attention.svelte');
const { routeBlockedNotification } = await import('./blocked-notification-route');
import type { FrontendNotification } from '$lib/types/notification-types';

function requests() {
  return sent.filter((m) => m.type === 'attention:request');
}

/**
 * The indicator has to answer two questions correctly: which tab flashes, and when it stops.
 * Getting the second wrong in either direction is what makes users ignore indicators — one that
 * outlives the look becomes noise, one that clears too early hides stalled work.
 */
describe('attention store', () => {
  beforeEach(() => {
    attentionStore.reset();
    sent.length = 0;
    chimes.mockClear();
    prefs.attentionSound = false;
  });

  it('chimes when something starts waiting out of sight, only if the setting is on', () => {
    attentionStore.noteActiveDesktop('d1');
    attentionStore.request('d2', 'a', 'Allow?');
    expect(chimes).not.toHaveBeenCalled();

    prefs.attentionSound = true;
    attentionStore.request('d2', 'b', 'Allow?');
    expect(chimes).toHaveBeenCalledTimes(1);
  });

  it('stays silent for a desktop the user is looking at', () => {
    prefs.attentionSound = true;
    attentionStore.noteActiveDesktop('d1');
    attentionStore.request('d1', 'a', 'Allow?');
    expect(chimes).not.toHaveBeenCalled();
  });

  it('lights the desktop that is waiting, and only that one', () => {
    attentionStore.request('d1', 'acp:s1', 'needs permission');

    expect(attentionStore.isWaiting('d1')).toBe(true);
    expect(attentionStore.isWaiting('d2')).toBe(false);
    expect(attentionStore.anyWaiting).toBe(true);
  });

  it('asks the host for the OS-level signal', () => {
    attentionStore.request('d1', 'acp:s1', 'write to config.json');

    const req = requests()[0];
    expect(req).toBeDefined();
    expect((req.payload as { body: string }).body).toBe('write to config.json');
  });

  it('is idempotent per source — a re-sent prompt does not need two clears', () => {
    attentionStore.request('d1', 'acp:s1', 'needs permission');
    attentionStore.request('d1', 'acp:s1', 'needs permission');
    expect(requests()).toHaveLength(1);

    attentionStore.clear('d1', 'acp:s1');
    expect(attentionStore.isWaiting('d1')).toBe(false);
  });

  it('stays lit while a second agent on the same desktop is still waiting', () => {
    attentionStore.request('d1', 'acp:s1', 'first');
    attentionStore.request('d1', 'acp:s2', 'second');

    attentionStore.clear('d1', 'acp:s1');
    expect(attentionStore.isWaiting('d1')).toBe(true);

    attentionStore.clear('d1', 'acp:s2');
    expect(attentionStore.isWaiting('d1')).toBe(false);
  });

  it('clears when the user views the tab, answered or not', () => {
    attentionStore.request('d1', 'acp:s1', 'needs permission');
    attentionStore.clearDesktop('d1');

    expect(attentionStore.isWaiting('d1')).toBe(false);
  });

  it('stops the OS signal only once nothing anywhere is waiting', () => {
    attentionStore.request('d1', 'acp:s1', 'first');
    attentionStore.request('d2', 'acp:s2', 'second');
    sent.length = 0;

    attentionStore.clearDesktop('d1');
    expect(sent.filter((m) => m.type === 'attention:clear')).toHaveLength(0);

    attentionStore.clearDesktop('d2');
    expect(sent.filter((m) => m.type === 'attention:clear')).toHaveLength(1);
  });

  it('ignores a clear for a desktop that was never waiting', () => {
    attentionStore.clear('d2', 'acp:nope');
    expect(sent).toHaveLength(0);
  });

  /**
   * The agent stopping for input is only news if the user cannot already see it. Flashing the tab
   * someone is looking at is how indicators get trained out of a user's attention — and it could
   * never clear, since clearing is keyed on activating a tab that is already active. "Looking" is
   * the open tab in a focused window; lose either half and the prompt is invisible again.
   */
  describe('visibility', () => {
    it('says nothing when the desktop is open and the window is focused', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.noteWindowFocus(true, 'd1');
      attentionStore.request('d1', 'acp:s1', 'finished');

      expect(attentionStore.isWaiting('d1')).toBe(false);
      expect(sent).toHaveLength(0);
    });

    it('still raises for the open desktop when the window is not focused', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.noteWindowFocus(false, null);
      attentionStore.request('d1', 'acp:s1', 'finished');

      expect(attentionStore.isWaiting('d1')).toBe(true);
    });

    it('raises for a background desktop even while the window is focused', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.noteWindowFocus(true, 'd1');
      attentionStore.request('d2', 'acp:s2', 'finished');

      expect(attentionStore.isWaiting('d2')).toBe(true);
    });

    it('does not re-light the tab the user is looking at when the same trigger arrives again', () => {
      // request() is called from component effects that re-run on the chat's own state; a re-run
      // for a prompt the user has in front of them must stay silent.
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d1', 'acp:s1', 'needs permission');
      attentionStore.request('d1', 'acp:s1', 'needs permission');

      expect(attentionStore.isWaiting('d1')).toBe(false);
      expect(sent).toHaveLength(0);
    });

    it('clears the active desktop when the window regains focus', () => {
      // Otherwise a desktop lit while the app was in the background flashes forever: the user
      // returns to the tab that is already active, so no activation ever fires to clear it.
      attentionStore.noteActiveDesktop('d1');
      attentionStore.noteWindowFocus(false, null);
      attentionStore.request('d1', 'acp:s1', 'finished');
      expect(attentionStore.isWaiting('d1')).toBe(true);

      attentionStore.noteWindowFocus(true, 'd1');
      expect(attentionStore.isWaiting('d1')).toBe(false);
    });

    it('clears a desktop when the user switches to it', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d2', 'acp:s2', 'needs permission');
      expect(attentionStore.isWaiting('d2')).toBe(true);

      attentionStore.noteActiveDesktop('d2');
      expect(attentionStore.isWaiting('d2')).toBe(false);
    });
  });

  /**
   * Looking is not answering. A prompt suppressed because the user had it in front of them — or
   * put down because they glanced at the tab — is still an unanswered prompt the moment they look
   * away, and a still-pending source must light its desktop again. The previous store recorded
   * "seen" once and for all, so one glance silenced a prompt for good; a user who switched
   * desktops and forgot never heard of it again.
   */
  describe('re-raising while still pending', () => {
    it('re-lights a desktop the user switches away from while its prompt is still pending', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d1', 'acp:s1', 'needs permission');
      expect(attentionStore.isWaiting('d1')).toBe(false);

      attentionStore.noteActiveDesktop('d2');

      expect(attentionStore.isWaiting('d1')).toBe(true);
      expect(requests()).toHaveLength(1);
    });

    it('re-lights every pending desktop when the window blurs', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d1', 'acp:s1', 'needs permission');
      expect(attentionStore.isWaiting('d1')).toBe(false);

      attentionStore.noteWindowFocus(false, null);

      expect(attentionStore.isWaiting('d1')).toBe(true);
    });

    it('re-lights a prompt the user glanced at and then left behind', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d2', 'acp:s2', 'needs permission');

      attentionStore.noteActiveDesktop('d2');       // looked: light goes down
      expect(attentionStore.isWaiting('d2')).toBe(false);

      attentionStore.noteActiveDesktop('d1');       // left without answering
      expect(attentionStore.isWaiting('d2')).toBe(true);
    });

    it('does not re-light a source that cleared while the user was looking', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d1', 'acp:s1', 'needs permission');
      attentionStore.clear('d1', 'acp:s1');           // answered

      attentionStore.noteActiveDesktop('d2');
      attentionStore.noteWindowFocus(false, null);

      expect(attentionStore.isWaiting('d1')).toBe(false);
      expect(sent).toHaveLength(0);
    });

    it('treats a request after clear() as a new trigger', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d1', 'acp:s1', 'first');
      attentionStore.clear('d1', 'acp:s1');

      attentionStore.noteWindowFocus(false, null);
      attentionStore.request('d1', 'acp:s1', 'second');

      expect(attentionStore.isWaiting('d1')).toBe(true);
    });
  });

  /**
   * Not everything that raises the indicator is a question. A permission prompt is still there
   * after you look at it; an agent that merely finished its turn is not. Making the second durable
   * meant every later departure from its desktop relit a chat with nothing to answer — and since
   * nothing ever answers idleness, no clear was ever coming.
   */
  describe('durability', () => {
    it('retires a non-durable source once the user looks at the desktop', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d2', 'chat:acp', 'Ready', { durable: false });
      expect(attentionStore.isWaiting('d2')).toBe(true);

      attentionStore.noteActiveDesktop('d2');         // looked
      expect(attentionStore.isWaiting('d2')).toBe(false);

      attentionStore.noteActiveDesktop('d1');         // left again
      expect(attentionStore.isWaiting('d2')).toBe(false);
      attentionStore.noteWindowFocus(false, null);
      expect(attentionStore.isWaiting('d2')).toBe(false);
    });

    it('keeps a durable source pending across the same look', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d2', 'acp:s2', 'needs permission');

      attentionStore.noteActiveDesktop('d2');
      expect(attentionStore.isWaiting('d2')).toBe(false);

      attentionStore.noteActiveDesktop('d1');
      expect(attentionStore.isWaiting('d2')).toBe(true);
    });

    it('does not record a non-durable source raised while the user is watching', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.noteWindowFocus(true, 'd1');
      attentionStore.request('d1', 'chat:acp', 'Ready', { durable: false });

      expect(sent).toHaveLength(0);

      // The screen already delivered it, so switching away is not a reason to say it again.
      attentionStore.noteActiveDesktop('d2');
      expect(attentionStore.isWaiting('d1')).toBe(false);
    });

    it('leaves a durable prompt raised while the user is watching pending', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.noteWindowFocus(true, 'd1');
      attentionStore.request('d1', 'acp:s1', 'needs permission');

      attentionStore.noteActiveDesktop('d2');
      expect(attentionStore.isWaiting('d1')).toBe(true);
    });

    it('lets a durable source on the same desktop outlive a retired one', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d2', 'chat:acp', 'Ready', { durable: false });
      attentionStore.request('d2', 'acp:s2', 'needs permission');

      attentionStore.noteActiveDesktop('d2');
      attentionStore.noteActiveDesktop('d1');

      expect(attentionStore.reasonsFor('d2').map((r) => r.source)).toEqual(['acp:s2']);
    });
  });

  /**
   * A shut-down desktop has nothing left that can wait on the user. Its bookkeeping must go with
   * it, or the taskbar keeps flashing for a prompt nobody can reach and a new desktop that
   * happens to reuse the id inherits a phantom.
   */
  describe('forgetting a desktop', () => {
    it('drops its light and its pending sources', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d2', 'acp:s2', 'needs permission');
      expect(attentionStore.isWaiting('d2')).toBe(true);
      sent.length = 0;

      attentionStore.forgetDesktop('d2');

      expect(attentionStore.isWaiting('d2')).toBe(false);
      expect(attentionStore.anyWaiting).toBe(false);
      expect(sent.filter((m) => m.type === 'attention:clear')).toHaveLength(1);

      // Nothing pending survives to be re-lit by a later blur.
      attentionStore.noteWindowFocus(false, null);
      expect(attentionStore.isWaiting('d2')).toBe(false);
    });

    it('does not disturb other desktops', () => {
      attentionStore.noteActiveDesktop('d1');
      attentionStore.request('d2', 'acp:s2', 'a');
      attentionStore.request('d3', 'acp:s3', 'b');

      attentionStore.forgetDesktop('d2');

      expect(attentionStore.isWaiting('d3')).toBe(true);
      expect(attentionStore.anyWaiting).toBe(true);
    });
  });
});

describe('attention: one wording, one history', () => {
  const titles = () => requests().map((m) => (m.payload as { title: string }).title);
  let notificationStore: typeof import('./notifications.svelte').notificationStore;

  beforeEach(async () => {
    ({ notificationStore } = await import('./notifications.svelte'));
    attentionStore.reset();
    sent.length = 0;
    notificationStore.notifications = [];
    attentionStore.noteActiveDesktop('d1');
  });

  it('titles the OS signal by what happened, not always "needs input"', () => {
    attentionStore.request('d2', 'a', 'Allow?', { desktopName: 'Desktop 2' });
    attentionStore.request('d2', 'b', 'claude finished', { desktopName: 'Desktop 2', durable: false });
    attentionStore.request('d2', 'c', 'Build done', { desktopName: 'Desktop 2', durable: false, kind: 'notice' });
    expect(titles()).toEqual(['Desktop 2 needs input', 'Finished on Desktop 2', 'Notification from Desktop 2']);
  });

  it('records what it told the user in the drawer, once, without a toast', () => {
    attentionStore.request('d2', 'a', 'claude finished', { desktopName: 'Desktop 2', durable: false });
    attentionStore.request('d2', 'a', 'claude finished', { desktopName: 'Desktop 2', durable: false });
    expect(notificationStore.notifications).toHaveLength(1);
    expect(notificationStore.notifications[0]).toMatchObject({ title: 'Finished on Desktop 2', message: 'claude finished' });
    expect(notificationStore.toasts).toHaveLength(0);
  });

  it('records nothing the user watched happen, and nothing already in the drawer', () => {
    attentionStore.request('d1', 'a', 'claude finished', { durable: false });
    attentionStore.request('d2', 'b', 'Process waiting', { logged: true });
    expect(notificationStore.notifications).toHaveLength(0);
  });

  it('does not re-record a relight', () => {
    attentionStore.request('d2', 'a', 'Allow?');
    attentionStore.noteActiveDesktop('d2');
    attentionStore.noteActiveDesktop('d1');
    expect(requests()).toHaveLength(2);
    expect(notificationStore.notifications).toHaveLength(1);
  });

  it('lights a desktop quietly for news and loudly for a question', () => {
    attentionStore.request('d2', 'done', 'claude finished', { durable: false });
    expect(attentionStore.urgencyFor('d2')).toBe('news');
    attentionStore.request('d2', 'ask', 'Allow?');
    expect(attentionStore.urgencyFor('d2')).toBe('needs-input');
    attentionStore.clear('d2', 'ask');
    expect(attentionStore.urgencyFor('d2')).toBe('news');
    expect(attentionStore.urgencyFor('d3')).toBeNull();
  });

  it('tells a source\'s new news: waiting, then finished, is two signals', () => {
    attentionStore.request('d2', 'chat', 'Claude is waiting for you');
    attentionStore.request('d2', 'chat', 'Claude finished', { durable: false });
    expect(titles()).toEqual(['Something needs your input', 'Finished']);
    expect(attentionStore.reasonsFor('d2').map((r) => r.reason)).toEqual(['Claude finished']);
  });
});

/**
 * A Blocked notification is inferred from terminal output ("Continue? [y/n]"), and nothing reports
 * when it is answered. As a durable source it was never cleared: every blur re-lit it and flashed
 * the taskbar, and coming back put the light straight down — a flash with nothing to explain it.
 */
describe('a Blocked notification from terminal output', () => {
  const blocked = {
    id: 'n1', sourceId: 'pty-1', source: 'ptySession', severity: 'inputRequired',
    title: 'Waiting for input', message: 'Continue? [y/n]', timestamp: '', demand: 'Blocked'
  } as FrontendNotification;
  let desktopFor: string | undefined;
  const deps = {
    resolve: () => (desktopFor
      ? { kind: 'focus' as const, desktopId: desktopFor, desktopName: 'Main' }
      : { kind: 'none' as const }),
    request: attentionStore.request
  };

  beforeEach(() => {
    attentionStore.reset();
    sent.length = 0;
    desktopFor = 'd1';
    attentionStore.noteActiveDesktop('d1');
  });

  it('flashes once, not again on every blur after the user has looked', () => {
    attentionStore.noteWindowFocus(false, null);
    expect(routeBlockedNotification(blocked, deps)).toBe(true);
    expect(requests()).toHaveLength(1);

    attentionStore.noteWindowFocus(true, 'd1');
    expect(attentionStore.isWaiting('d1')).toBe(false);

    attentionStore.noteWindowFocus(false, null);
    attentionStore.noteWindowFocus(true, 'd1');
    attentionStore.noteWindowFocus(false, null);
    expect(requests()).toHaveLength(1);
    expect(attentionStore.anyWaiting).toBe(false);
  });

  it('lights a background desktop as a question until the user opens it', () => {
    desktopFor = 'd2';
    routeBlockedNotification(blocked, deps);
    expect(attentionStore.urgencyFor('d2')).toBe('needs-input');

    attentionStore.noteActiveDesktop('d2');
    attentionStore.noteActiveDesktop('d1');
    expect(attentionStore.isWaiting('d2')).toBe(false);
    expect(requests()).toHaveLength(1);
  });

  it('leaves the notification to a toast when no desktop claims its source', () => {
    desktopFor = undefined;
    expect(routeBlockedNotification(blocked, deps)).toBe(false);
    expect(requests()).toHaveLength(0);
  });

  it('leaves it to a toast when the source is on a detached desktop — there is no tab to light', () => {
    const detached = {
      resolve: () => ({ kind: 'detached' as const, desktopId: 'd9', desktopName: 'Away' }),
      request: attentionStore.request
    };
    expect(routeBlockedNotification(blocked, detached)).toBe(false);
    expect(requests()).toHaveLength(0);
  });
});
