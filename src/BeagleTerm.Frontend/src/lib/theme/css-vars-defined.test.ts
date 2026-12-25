import { describe, it, expect } from 'vitest';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { THEME_SLOTS } from './slots';

/**
 * Every `var(--name)` the frontend reads names a custom property something defines: a theme slot
 * (applied to :root as `--<slot>`), a declaration in any stylesheet or component, or a
 * `style:--name` / `setProperty('--name')` write.
 *
 * An undefined name fails silently — the declaration is invalid at computed-value time and the
 * property falls back to its fallback or its initial value, so `color: var(--text-secondary)` was
 * the inherited colour in both themes and no contrast test could see it. Twenty-four names had
 * drifted that way (`--text-secondary`, `--accent-color`, `--surface-2`, `--bg-terminal`, …).
 */

const SRC = fileURLToPath(new URL('../../', import.meta.url));

function files(dir: string, out: string[] = []): string[] {
  for (const name of readdirSync(dir)) {
    if (name === 'node_modules' || name === 'dist') continue;
    const p = join(dir, name);
    if (statSync(p).isDirectory()) files(p, out);
    else if (/\.(svelte|ts|css|js)$/.test(name) && !/\.test\.ts$/.test(name)) out.push(p);
  }
  return out;
}

describe('CSS custom properties', () => {
  it('every var(--name) read in src/ is defined somewhere', () => {
    const all = files(SRC);
    const defined = new Set<string>((THEME_SLOTS as readonly string[]).map((s) => `--${s}`));
    const texts = all.map((f) => [f, readFileSync(f, 'utf8')] as const);
    // The document a program's page is shown in sets names that src/ writes into that page.
    const frame = readFileSync(join(SRC, '../public/frame.html'), 'utf8');
    for (const t of [...texts.map(([, text]) => text), frame]) {
      for (const m of t.matchAll(/(?<![\w-])(--[a-zA-Z][\w-]*)\s*:/g)) defined.add(m[1]);
      for (const m of t.matchAll(/setProperty\(\s*['"`](--[\w-]+)/g)) defined.add(m[1]);
      for (const m of t.matchAll(/style:(--[\w-]+)/g)) defined.add(m[1]);
    }
    const missing: string[] = [];
    for (const [f, t] of texts) {
      t.split('\n').forEach((line, i) => {
        // A name built at runtime (`var(--ansi-${name})`) is checked where its parts are defined.
        for (const m of line.matchAll(/var\(\s*(--[\w-]+)(?![\w$-])/g)) {
          if (defined.has(m[1])) continue;
          missing.push(`${relative(SRC, f).replace(/\\/g, '/')}:${i + 1} ${m[1]}`);
        }
      });
    }
    expect(missing).toEqual([]);
  });
});
