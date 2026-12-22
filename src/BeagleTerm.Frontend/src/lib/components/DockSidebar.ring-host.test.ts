import { describe, it, expect } from 'vitest';

/**
 * The dock drawer has no frame of its own: a ring is drawn per row and per card, never around the
 * whole drawer. A StateRing is an absolutely placed overlay (`inset: 0`) that sizes itself to the
 * nearest POSITIONED ancestor; a row of background work that was not positioned handed its ring to the
 * drawer (`.dock-sidebar` is `position: relative`), which then showed a green outline around its
 * whole area ("the dock has a border").
 *
 * Read from the source: unit tests do not apply component CSS.
 */
import dockWorkItem from './DockWorkItem.svelte?raw';

function rule(source: string, selector: string): Record<string, string> {
  const style = source.slice(source.indexOf('<style'));
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const match = new RegExp(`(?:^|\\n)\\s*${escaped}\\s*\\{([^}]*)\\}`).exec(style);
  expect(match, `no rule for ${selector}`).not.toBeNull();
  const out: Record<string, string> = {};
  for (const decl of match![1].replace(/\/\*[\s\S]*?\*\//g, '').split(';')) {
    const i = decl.indexOf(':');
    if (i > 0) out[decl.slice(0, i).trim()] = decl.slice(i + 1).trim();
  }
  return out;
}

/** The class of the element that directly holds each `<StateRing` in the markup. */
function ringHosts(source: string): string[] {
  const markup = source.slice(0, source.indexOf('<style'));
  const hosts: string[] = [];
  const re = /<StateRing\b/g;
  let m: RegExpExecArray | null;
  while ((m = re.exec(markup))) {
    const before = markup.slice(0, m.index);
    const open = [...before.matchAll(/<div\b[^>]*class="([^"]+)"/g)].at(-1);
    hosts.push(open?.[1].split(/\s+/)[0] ?? '');
  }
  return hosts;
}

describe('the dock drawer is not framed by a row\'s ring', () => {
  it('every element that holds a StateRing in the drawer is positioned, so the ring stays on it', () => {
    const hosts = ringHosts(dockWorkItem);
    expect(hosts.length).toBeGreaterThan(0);
    for (const host of hosts) {
      expect(rule(dockWorkItem, `.${host}`).position, `.${host} holds a StateRing`).toBe('relative');
    }
  });
});
