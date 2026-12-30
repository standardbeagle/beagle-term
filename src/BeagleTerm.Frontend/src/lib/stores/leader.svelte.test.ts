// @vitest-environment happy-dom
/** The leader store: the pause timer, the counts it keeps, the learned keys and re-optimize. */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const sent: { type: string; payload: { key: string; value: string } }[] = [];
const stored = new Map<string, string>();
let keysConfig: { leader: string | null; binds: unknown[]; problems: string[] };

vi.mock('$lib/stores/messages', () => ({ send: (type: string, payload: never) => sent.push({ type, payload }) }));
vi.mock('$lib/stores/ui-prefs', () => ({
  loadUiPrefs: async (keys: string[], onValue: (k: string, v: string | null) => void) => {
    for (const k of keys) onValue(k, stored.get(k) ?? null);
    return true;
  }
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: async () => ({ ok: true, value: keysConfig }) }));
vi.mock('$lib/stores/preferences.svelte', () => ({ contributePreference: (s: { default: string }) => ({ value: s.default }) }));

import { createLeaderStore, LAYOUT_KEY, LEADER_MENU_DELAY_MS, USAGE_KEY } from './leader.svelte';

const key = (code: string, k: string, ctrlKey = false) =>
  ({ code, key: k, ctrlKey, shiftKey: false, altKey: false, metaKey: false }) as unknown as KeyboardEvent;
const LEADER = key('Quote', "'", true);
const lastWrite = (k: string) => [...sent].reverse().find((m) => m.payload.key === k)?.payload.value;

beforeEach(() => {
  sent.length = 0;
  stored.clear();
  keysConfig = { leader: null, binds: [], problems: [] };
  vi.useFakeTimers();
});
afterEach(() => vi.useRealTimers());

async function started() {
  const store = createLeaderStore(() => "ctrl+'");
  store.initialize();
  await vi.advanceTimersByTimeAsync(0);
  return store;
}

describe('leader store', () => {
  it('shows the menu only after the pause, and never for a sequence typed faster', async () => {
    const store = await started();
    store.handle(LEADER);
    expect(store.state).toMatchObject({ armed: true, shown: false });
    vi.advanceTimersByTime(LEADER_MENU_DELAY_MS - 1);
    expect(store.state.shown).toBe(false);
    vi.advanceTimersByTime(1);
    expect(store.state.shown).toBe(true);
    store.handle(key('Escape', 'Escape'));
    store.handle(LEADER);
    store.handle(key('Escape', 'Escape'));
    vi.advanceTimersByTime(LEADER_MENU_DELAY_MS * 2);
    expect(store.state).toMatchObject({ armed: false, shown: false });
  });

  it('counts only commands of the tree, and keeps the counts', async () => {
    stored.set(USAGE_KEY, '{"pane:split":2,"junk":"x"}');
    const store = await started();
    store.record('pane:split');
    store.record('/home/someone/secret');
    expect(store.usage).toEqual({ 'pane:split': 3 });
    expect(JSON.parse(lastWrite(USAGE_KEY)!)).toEqual({ 'pane:split': 3 });
  });

  it('keeps the learned keys as use changes, and moves them only when re-optimize is applied', async () => {
    const store = await started();
    const learned = lastWrite(LAYOUT_KEY)!;
    for (let i = 0; i < 500; i++) store.record('files:modules');
    expect(store.layout.learned).toEqual(JSON.parse(learned));
    store.proposeReoptimize();
    expect(store.proposal!.moves.map((m) => m.id)).toContain('files:modules');
    expect(store.layout.learned).toEqual(JSON.parse(learned));
    store.applyReoptimize();
    expect(store.layout.learned).not.toEqual(JSON.parse(learned));
    expect(lastWrite(LAYOUT_KEY)).not.toEqual(learned);
    store.restorePrevious();
    expect(store.layout.learned).toEqual(JSON.parse(learned));
    expect(store.canRestore).toBe(false);
  });

  it('takes the leader and the bindings from keys.kdl', async () => {
    keysConfig = { leader: 'ctrl+b', binds: [{ key: 'j', id: 'app:settings', source: 'keys.kdl:2' }], problems: [] };
    const store = await started();
    expect(store.label).toBe('Ctrl+B');
    const entry = store.layout.root.entries.find((e) => e.code === 'KeyJ');
    expect(entry).toMatchObject({ kind: 'leaf', leaf: { id: 'app:settings' } });
  });

  it.each(['process:picker', 'plugins:open'])('starts with saved keys and counts for %s, a command that is gone', async (gone) => {
    const saved = await started().then((s) => s.layout.learned);
    stored.set(LAYOUT_KEY, JSON.stringify({ ...saved, root: { ...saved.root, KeyJ: gone }, groups: { ...saved.groups, terminal: { ...saved.groups.terminal, KeyJ: gone } } }));
    stored.set(USAGE_KEY, JSON.stringify({ [gone]: 900 }));
    keysConfig = { leader: null, binds: [{ key: 'j', id: gone, source: 'keys.kdl:3' }], problems: [] };

    const store = await started();

    const everywhere = store.layout.root.entries.flatMap((e) => (e.kind === 'group' ? e.group.entries : [e]));
    expect(everywhere.length).toBeGreaterThan(20);
    expect(everywhere.some((e) => e.kind === 'leaf' && e.leaf.id === gone)).toBe(false);
    // The user's own line is named in the key sheet, and nothing else is wrong.
    expect(store.problems).toEqual([`keys.kdl:3: no command or group "${gone}"`]);
    store.proposeReoptimize();
    expect(JSON.stringify(store.proposal?.moves ?? [])).not.toContain(gone);
  });

  it('says once that Ctrl+B moved', async () => {
    const store = await started();
    const ctrlB = key('KeyB', 'b', true);
    expect(store.takeMovedNotice(ctrlB)).toBe(true);
    expect(store.takeMovedNotice(ctrlB)).toBe(false);
  });
});
