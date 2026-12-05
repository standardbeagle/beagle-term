import { describe, expect, it } from 'vitest';
import { buildProcessMenu, type ProcessMenuActs, type ProcessMenuFacts } from './process-menu';

function facts(over: Partial<ProcessMenuFacts> = {}): ProcessMenuFacts {
  return { type: 'powershell', docked: false, remote: false, disconnected: false, connecting: false, ...over };
}

function recorder() {
  const calls: string[] = [];
  const acts: ProcessMenuActs = {
    rename: () => { calls.push('rename'); },
    toggleDock: () => { calls.push('toggleDock'); },
    detach: () => { calls.push('detach'); },
    clear: () => { calls.push('clear'); },
    close: () => { calls.push('close'); }
  };
  return { acts, calls };
}

const labels = (f: ProcessMenuFacts) => buildProcessMenu(f, recorder().acts).map((i) => i.label);

describe('buildProcessMenu', () => {
  it('offers Rename, Dock and Close for a local process', () => {
    expect(labels(facts())).toEqual(['Rename', 'Dock to right rail', 'Close']);
  });

  it('says Restore from dock for a docked process', () => {
    expect(labels(facts({ docked: true }))).toEqual(['Rename', 'Restore from dock', 'Close']);
  });

  it('adds Detach for a remote process, disabled once its host is down', () => {
    const up = buildProcessMenu(facts({ remote: true }), recorder().acts);
    expect(up.map((i) => i.label)).toEqual(['Rename', 'Dock to right rail', 'Detach', 'Close']);
    expect(up[2].disabled).toBe(false);
    expect(buildProcessMenu(facts({ remote: true, disconnected: true }), recorder().acts)[2].disabled).toBe(true);
  });

  it('names Close for what it does to an agent and to a connect in flight', () => {
    expect(labels(facts({ type: 'agent' })).at(-1)).toBe('Close (ends the agent)');
    expect(labels(facts({ connecting: true })).at(-1)).toBe('Cancel connection and close');
  });

  it('closes an ended process by clearing it, never by a kill', () => {
    const r = recorder();
    const items = buildProcessMenu(
      facts({ clear: { label: 'Close — remove this ended process from the desktop', removesProcess: true } }), r.acts);
    expect(items.map((i) => i.label)).toEqual(['Rename', 'Dock to right rail', 'Close']);
    items[2].action();
    expect(r.calls).toEqual(['clear']);
  });

  it('offers a live process its clear beside Close, with the tooltip cut to its first clause', () => {
    const r = recorder();
    const items = buildProcessMenu(
      facts({ clear: { label: 'Dismiss lost terminals — the daemon restarted', removesProcess: false } }), r.acts);
    expect(items.map((i) => i.label)).toEqual(['Rename', 'Dock to right rail', 'Dismiss lost terminals', 'Close']);
    items[2].action();
    items[3].action();
    expect(r.calls).toEqual(['clear', 'close']);
  });

  it('offers the pane its auto-continue switch only while auto-continue is on', () => {
    let flipped = 0;
    const acts = { ...recorder().acts, toggleAutoContinue: () => { flipped++; } };
    expect(buildProcessMenu(facts({}), acts).map((i) => i.label)).not.toContain('Turn off auto-continue after restart');
    const on = buildProcessMenu(facts({ autoContinue: true }), acts);
    expect(on.map((i) => i.label)).toEqual(['Rename', 'Dock to right rail', 'Turn off auto-continue after restart', 'Close']);
    on[2].action();
    expect(flipped).toBe(1);
    expect(buildProcessMenu(facts({ autoContinue: false }), acts)[2].label).toBe('Turn on auto-continue after restart');
  });
});
