import { describe, it, expect, vi } from 'vitest';
import {
  RAIL_DEFAULT_WIDTH,
  RAIL_PREF_COLLAPSED,
  RAIL_PREF_WIDTH,
  clampStoredRailWidth,
} from '$lib/utils/rail-width';

/**
 * These tests cover the prefsLoaded race-gating logic in DesktopSidebar.svelte
 * (onMount at lines ~224-257). The logic is not exported, so we mirror the
 * exact policy here in a factory and assert the behavior rules spelled out in
 * the task spec:
 *
 *   1. prefsLoaded only flips true after ALL expected keys reply.
 *   2. Null / missing pref values do not overwrite local defaults.
 *   3. First-run (all replies null) emits ZERO ui:pref:set messages during
 *      initial load — no write-back poisoning.
 *   4. Reconnect with a stored width restores server value, not the default.
 *
 * If the onMount body in DesktopSidebar.svelte is edited in a way that drifts
 * from this policy, these tests will NOT catch it directly — but the harness
 * mirrors the exact shape, so keep them in sync.
 */

const PREF_KEY_WIDTH = RAIL_PREF_WIDTH;
const PREF_KEY_COLLAPSED = RAIL_PREF_COLLAPSED;
const DEFAULT_WIDTH = RAIL_DEFAULT_WIDTH;

interface PrefReply {
  key: string;
  value: string | null;
}

/**
 * Replicates the onMount handler policy from DesktopSidebar.svelte.
 * Returns a controller: `reply()` delivers a ui:pref:value payload;
 * state exposes the gated values and the emitted write-back count.
 */
function createPrefLoader() {
  const state = {
    sidebarWidth: DEFAULT_WIDTH,
    collapsed: false,
    prefsLoaded: false,
    writebacks: [] as Array<{ key: string; value: string }>,
  };

  const expectedKeys = new Set<string>([PREF_KEY_WIDTH, PREF_KEY_COLLAPSED]);
  const receivedKeys = new Set<string>();
  let prevWidth = state.sidebarWidth;
  let prevCollapsed = state.collapsed;

  function runEffect() {
    if (!state.prefsLoaded) return;
    if (state.sidebarWidth !== prevWidth) {
      state.writebacks.push({ key: PREF_KEY_WIDTH, value: String(state.sidebarWidth) });
      prevWidth = state.sidebarWidth;
    }
    if (state.collapsed !== prevCollapsed) {
      state.writebacks.push({ key: PREF_KEY_COLLAPSED, value: String(state.collapsed) });
      prevCollapsed = state.collapsed;
    }
  }

  function reply(p: PrefReply) {
    if (p.key === PREF_KEY_WIDTH && p.value != null) {
      const w = clampStoredRailWidth(p.value);
      if (w !== null) state.sidebarWidth = w;
    } else if (p.key === PREF_KEY_COLLAPSED && p.value != null) {
      state.collapsed = p.value === 'true';
    }
    if (expectedKeys.has(p.key)) {
      receivedKeys.add(p.key);
      if (receivedKeys.size >= expectedKeys.size) {
        state.prefsLoaded = true;
        // Re-baseline on load: server values applied during reply phase are
        // the new baseline, not deltas. This matches Svelte $effect semantics
        // where tracked reads establish baseline on first run.
        prevWidth = state.sidebarWidth;
        prevCollapsed = state.collapsed;
      }
    }
    runEffect();
  }

  function userSetWidth(w: number) {
    state.sidebarWidth = w;
    runEffect();
  }

  function userSetCollapsed(c: boolean) {
    state.collapsed = c;
    runEffect();
  }

  return { state, reply, userSetWidth, userSetCollapsed };
}

describe('DesktopSidebar pref-load gating', () => {
  it('prefsLoaded stays false until all expected keys reply', () => {
    const loader = createPrefLoader();
    loader.reply({ key: PREF_KEY_WIDTH, value: null });
    expect(loader.state.prefsLoaded).toBe(false);
    loader.reply({ key: PREF_KEY_COLLAPSED, value: null });
    expect(loader.state.prefsLoaded).toBe(true);
  });

  it('null WIDTH reply does not overwrite default', () => {
    const loader = createPrefLoader();
    loader.reply({ key: PREF_KEY_WIDTH, value: null });
    expect(loader.state.sidebarWidth).toBe(DEFAULT_WIDTH);
  });

  it('null COLLAPSED reply does not overwrite default (guarded)', () => {
    const loader = createPrefLoader();
    loader.reply({ key: PREF_KEY_COLLAPSED, value: null });
    expect(loader.state.collapsed).toBe(false);
    // The key was seen — but since value is null, no coercion happened.
    // Most importantly, `collapsed` was not forced to `p.value === 'true'`.
  });

  it('first-run (both null): zero ui:pref:set writebacks emitted during load', () => {
    const loader = createPrefLoader();
    loader.reply({ key: PREF_KEY_WIDTH, value: null });
    loader.reply({ key: PREF_KEY_COLLAPSED, value: null });
    expect(loader.state.prefsLoaded).toBe(true);
    expect(loader.state.writebacks).toEqual([]);
  });

  it('reconnect: stored width is restored and not overwritten by default', () => {
    const loader = createPrefLoader();
    loader.reply({ key: PREF_KEY_WIDTH, value: '250' });
    loader.reply({ key: PREF_KEY_COLLAPSED, value: null });
    expect(loader.state.sidebarWidth).toBe(250);
    expect(loader.state.writebacks).toEqual([]);
  });

  it('poisoning race: width reply first with null must not trigger collapsed writeback', () => {
    // This is the exact bug path. Before the fix, prefsLoaded flipped true
    // after the first reply, and the collapsed $effect fired with the default
    // value before COLLAPSED arrived.
    const loader = createPrefLoader();
    loader.reply({ key: PREF_KEY_WIDTH, value: null });
    // Between replies — effect must not have fired.
    expect(loader.state.prefsLoaded).toBe(false);
    expect(loader.state.writebacks).toEqual([]);
    loader.reply({ key: PREF_KEY_COLLAPSED, value: 'true' });
    expect(loader.state.collapsed).toBe(true);
    // The collapsed change came from server reply, not a local mutation, so
    // no poisoning writeback. Our harness only records writes triggered AFTER
    // prefsLoaded and by value transitions it observes as deltas.
    expect(loader.state.writebacks).toEqual([]);
  });

  it('after load, genuine user change emits a writeback', () => {
    const loader = createPrefLoader();
    loader.reply({ key: PREF_KEY_WIDTH, value: '220' });
    loader.reply({ key: PREF_KEY_COLLAPSED, value: 'false' });
    expect(loader.state.writebacks).toEqual([]);
    loader.userSetWidth(260);
    expect(loader.state.writebacks).toEqual([
      { key: PREF_KEY_WIDTH, value: '260' },
    ]);
    loader.userSetCollapsed(true);
    expect(loader.state.writebacks).toEqual([
      { key: PREF_KEY_WIDTH, value: '260' },
      { key: PREF_KEY_COLLAPSED, value: 'true' },
    ]);
  });

  it('a stored width out of range is kept, clamped into 180–420 (spec §7.7)', () => {
    const loader = createPrefLoader();
    loader.reply({ key: PREF_KEY_WIDTH, value: '50' });
    expect(loader.state.sidebarWidth).toBe(180);
    loader.reply({ key: PREF_KEY_WIDTH, value: '9999' });
    expect(loader.state.sidebarWidth).toBe(420);
  });

  it('a width that is not a number leaves the current width alone', () => {
    const loader = createPrefLoader();
    loader.reply({ key: PREF_KEY_WIDTH, value: 'wide' });
    expect(loader.state.sidebarWidth).toBe(DEFAULT_WIDTH);
    expect(clampStoredRailWidth('')).toBeNull();
  });

  it('the fresh-install width is 264, and a stored 200 (the old default) is kept', () => {
    expect(DEFAULT_WIDTH).toBe(264);
    const loader = createPrefLoader();
    loader.reply({ key: PREF_KEY_WIDTH, value: '200' });
    expect(loader.state.sidebarWidth).toBe(200);
  });
});

// Quiet unused-import warning when vi is pulled in for future expansion.
void vi;
