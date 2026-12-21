import { describe, it, expect } from 'vitest';
import {
  activeTab, CLI_TAB, EMPTY_RECORD, forgetTab, MAX_KNOWN, nextTab, parseRecord, parseTabKey, seeTabs, selectTab,
  surfaceTabKey, widgetTabKey
} from './pane-tabs';

/**
 * The pane-tabs rules (model `pane-tabs`): a panel the pane has not seen takes its front, the CLI is the tab
 * beside it, and the front is the user's from then on — a re-post or a reload never takes it back.
 */
const usage = surfaceTabKey('proc-1', 'usage');
const chart = surfaceTabKey('proc-1', 'chart');

describe('tab keys', () => {
  it('round-trips surface and widget keys, ids with colons included', () => {
    expect(parseTabKey(surfaceTabKey('p:1', 'a:b'))).toEqual({ kind: 'surface', owner: 'p:1', id: 'a:b' });
    expect(parseTabKey(widgetTabKey('w/1'))).toEqual({ kind: 'widget', id: 'w/1' });
    expect(parseTabKey(CLI_TAB)).toEqual({ kind: 'cli' });
  });

  it('refuses what is not a key', () => {
    for (const bad of ['', 'surface:', 'surface:a', 'widget:', 'x:y', 'surface:%E0%A4%A:x']) expect(parseTabKey(bad)).toBeNull();
  });
});

describe('a posted panel takes the pane (posted-panel-gets-the-space)', () => {
  it('a panel not seen before comes to the front; the CLI stays a tab', () => {
    const r = seeTabs(EMPTY_RECORD, [CLI_TAB, usage]);
    expect(r.active).toBe(usage);
    expect(activeTab(r, [CLI_TAB, usage])).toBe(usage);
  });

  it('of several arriving at once, the newest takes the front', () => {
    expect(seeTabs(EMPTY_RECORD, [CLI_TAB, usage, chart]).active).toBe(chart);
  });

  it('a panel the pane already knows never takes the front back from the user', () => {
    let r = seeTabs(EMPTY_RECORD, [CLI_TAB, usage]);
    r = selectTab(r, CLI_TAB);
    expect(seeTabs(r, [CLI_TAB, usage])).toBe(r);
    expect(activeTab(r, [CLI_TAB, usage])).toBe(CLI_TAB);
  });

  it('keeps a key while it is absent (still loading after a reload): it is not new when it arrives', () => {
    let r = selectTab(seeTabs(EMPTY_RECORD, [CLI_TAB, usage]), CLI_TAB);
    r = seeTabs(r, [CLI_TAB]);
    expect(r.known).toContain(usage);
    expect(seeTabs(r, [CLI_TAB, usage]).active).toBe(CLI_TAB);
  });
});

describe('the front is a tab (front-is-a-tab)', () => {
  it('a recorded front that is not in the pane shows the CLI', () => {
    const r = seeTabs(EMPTY_RECORD, [CLI_TAB, usage]);
    expect(activeTab(r, [CLI_TAB])).toBe(CLI_TAB);
  });

  it('forgetting the front panel brings the CLI back and makes a re-post new again', () => {
    const r = forgetTab(seeTabs(EMPTY_RECORD, [CLI_TAB, usage]), usage);
    expect(r).toEqual({ active: CLI_TAB, known: [] });
    expect(seeTabs(r, [CLI_TAB, usage]).active).toBe(usage);
  });

  it('cycles through the tabs, wrapping both ways', () => {
    const keys = [CLI_TAB, usage, chart];
    expect(nextTab(keys, CLI_TAB)).toBe(usage);
    expect(nextTab(keys, chart)).toBe(CLI_TAB);
    expect(nextTab(keys, CLI_TAB, -1)).toBe(chart);
    expect(nextTab([], CLI_TAB)).toBe(CLI_TAB);
  });
});

describe('records', () => {
  it('reads back only valid keys, bounded, defaulting the front to the CLI', () => {
    const many = Array.from({ length: MAX_KNOWN + 10 }, (_, i) => surfaceTabKey('p', `s${i}`));
    const r = parseRecord({ active: 'nonsense', known: [...many, 7, 'junk', CLI_TAB] })!;
    expect(r.active).toBe(CLI_TAB);
    expect(r.known).toHaveLength(MAX_KNOWN);
    expect(r.known.at(-1)).toBe(surfaceTabKey('p', `s${MAX_KNOWN + 9}`));
    expect(parseRecord(null)).toBeNull();
  });

  it('remembers at most MAX_KNOWN seen keys, the oldest going first', () => {
    let r = EMPTY_RECORD;
    for (let i = 0; i < MAX_KNOWN + 3; i++) r = seeTabs(r, [CLI_TAB, surfaceTabKey('p', `s${i}`)]);
    expect(r.known).toHaveLength(MAX_KNOWN);
    expect(r.known).not.toContain(surfaceTabKey('p', 's0'));
  });
});
