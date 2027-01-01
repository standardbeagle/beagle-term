import { describe, it, expect } from 'vitest';

/**
 * The command form is a flex column that scrolls as a whole (max-height: 80vh). The built command
 * line (`.cf-line`) once scrolled sideways: its end was out of sight, and as a scroll container it
 * had no minimum height, so a form taller than the cap squeezed it to half a line under the
 * buttons. Now it wraps. Read from the source: happy-dom does no layout.
 */
import source from './CommandForm.svelte?raw';

function rule(selector: string): Record<string, string> {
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

describe('command form layout', () => {
  it('scrolls as a whole column', () => {
    const form = rule('.command-form');
    expect(form.display).toBe('flex');
    expect(form['flex-direction']).toBe('column');
    expect(form['max-height']).toBe('80vh');
    expect(form.overflow).toBe('auto');
  });

  it('never shrinks a child, so the built command line keeps its full height', () => {
    expect(rule('.command-form > *')['flex-shrink']).toBe('0');
  });

  it('wraps the built command line, so all of it can be read before Run', () => {
    const line = rule('.cf-line');
    expect(line['white-space']).toBe('pre-wrap');
    expect(line['overflow-wrap']).toBe('anywhere');
    expect(line['overflow-x']).toBeUndefined();
  });
});
