import { describe, it, expect } from 'vitest';

/**
 * A StateRing given `body` draws its working light BEHIND the host's content (z-index -1) and covers all but the rim
 * with `--ring-body`. That holds only if the host is its own stacking context (else the light lands behind the host's
 * own background, or further) and keeps `--ring-body` equal to the background it paints (else the card's inside
 * changes colour while it works). Read from the source: unit tests do not apply component CSS.
 */
import dockCard from './DockCard.svelte?raw';
import dockIcon from './DockIcon.svelte?raw';

function rule(source: string, selector: string): string {
  const style = source.slice(source.indexOf('<style'));
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const match = new RegExp(`(?:^|\\n)\\s*${escaped}\\s*\\{([^}]*)\\}`).exec(style);
  expect(match, `no rule for ${selector}`).not.toBeNull();
  return match![1].replace(/\/\*[\s\S]*?\*\//g, '');
}

describe('a ring host with a body is isolated and paints its ring body', () => {
  for (const [name, source, host] of [['DockCard', dockCard, '.dock-card'], ['DockIcon', dockIcon, '.icon-face']] as const) {
    it(`${name} gives its ring a body`, () => {
      expect(source).toMatch(/<StateRing\b[^>]*\bbody\b/);
      const r = rule(source, host);
      expect(r).toMatch(/isolation:\s*isolate/);
      expect(r).toMatch(/--ring-body:/);
      expect(r).toMatch(/background(?:-color)?:\s*var\(--ring-body\)/);
      // Every other background the host itself takes goes through the same variable (its pseudo-elements are its own).
      const style = source.slice(source.indexOf('<style'));
      const hostRules = [...style.matchAll(/([^{}]+)\{([^{}]*)\}/g)]
        .filter((m) => !m[1].includes('::') && m[1].trim().split(',').some((sel) => sel.trim().endsWith(host) || sel.trim().startsWith(host + ':') || new RegExp(`${host.replace('.', '\\.')}(\\[|\\.|:)[^ ]*$`).test(sel.trim())));
      for (const m of hostRules) expect(m[2], m[1].trim()).not.toMatch(/(?:^|[;\s])background(?:-color)?:(?!\s*var\(--ring-body\))/);
    });
  }
});
