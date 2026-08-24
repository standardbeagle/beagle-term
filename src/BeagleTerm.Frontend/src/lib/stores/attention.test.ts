import { describe, it, expect, vi, beforeEach } from 'vitest';

const sent: Array<{ type: string; payload: unknown }> = [];
vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: unknown) => { sent.push({ type, payload }); }
}));

const { attentionStore } = await import('./attention.svelte');

/**
 * The indicator has to answer two questions correctly: which tab flashes, and when it stops.
 * Getting the second wrong in either direction is what makes users ignore indicators — one that
 * outlives the look becomes noise, one that clears too early hides stalled work.
 */
describe('attention store', () => {
  beforeEach(() => {
    sent.length = 0;
    attentionStore.clearDesktop('d1');
    attentionStore.clearDesktop('d2');
    sent.length = 0;
  });

  it('lights the desktop that is waiting, and only that one', () => {
    attentionStore.request('d1', 'acp:s1', 'needs permission');

    expect(attentionStore.isWaiting('d1')).toBe(true);
    expect(attentionStore.isWaiting('d2')).toBe(false);
    expect(attentionStore.anyWaiting).toBe(true);
  });

  it('asks the host for the OS-level signal', () => {
    attentionStore.request('d1', 'acp:s1', 'write to config.json');

    const req = sent.find((m) => m.type === 'attention:request');
    expect(req).toBeDefined();
    expect((req!.payload as { body: string }).body).toBe('write to config.json');
  });

  it('is idempotent per source — a re-sent prompt does not need two clears', () => {
    attentionStore.request('d1', 'acp:s1', 'needs permission');
    attentionStore.request('d1', 'acp:s1', 'needs permission');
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
   * never clear, since clearing is keyed on activating a tab that is already active.
   */
  describe('visibility', () => {
    it('says nothing when the desktop is open and the window is focused', () => {
      attentionStore.noteWindowFocus(true, null);
      attentionStore.request('d1', 'acp:s1', 'finished', { visible: true });

      expect(attentionStore.isWaiting('d1')).toBe(false);
      expect(sent).toHaveLength(0);
    });

    it('still raises for the open desktop when the window is not focused', () => {
      attentionStore.noteWindowFocus(false, null);
      attentionStore.request('d1', 'acp:s1', 'finished', { visible: true });

      expect(attentionStore.isWaiting('d1')).toBe(true);
      attentionStore.noteWindowFocus(true, null);
    });

    it('raises for a background desktop even while the window is focused', () => {
      attentionStore.noteWindowFocus(true, null);
      attentionStore.request('d2', 'acp:s2', 'finished', { visible: false });

      expect(attentionStore.isWaiting('d2')).toBe(true);
    });

    it('clears the active desktop when the window regains focus', () => {
      // Otherwise a desktop lit while the app was in the background flashes forever: the user
      // returns to the tab that is already active, so no activation ever fires to clear it.
      attentionStore.noteWindowFocus(false, null);
      attentionStore.request('d1', 'acp:s1', 'finished', { visible: true });
      expect(attentionStore.isWaiting('d1')).toBe(true);

      attentionStore.noteWindowFocus(true, 'd1');
      expect(attentionStore.isWaiting('d1')).toBe(false);
    });
  });
});
