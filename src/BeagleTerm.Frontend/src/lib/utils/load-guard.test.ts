// @vitest-environment happy-dom
import { describe, it, expect } from 'vitest';
import guard from '../../../public/load-guard.js?raw';
import index from '../../../index.html?raw';
import mobile from '../../../mobile.html?raw';
import pair from '../../../pair.html?raw';
import { withGuard } from '../../dev-server/load-guard-page';

/** What the guard does in a page is page-load-retries.spec.ts's, in a real browser. This pins how it is delivered. */
describe('load-guard.js', () => {
  it('is the first script of every page, and plain: it works when nothing else loaded', () => {
    for (const html of [index, mobile, pair]) {
      const scripts = [...html.matchAll(/<script\b[^>]*>/g)].map((m) => m[0]);
      expect(scripts[0]).toBe('<script src="/load-guard.js">');
      expect(scripts.filter((s) => s.includes('type="module"'))).toHaveLength(1);
    }
    expect(guard).not.toMatch(/^\s*(import\s|export\s)/m);
    expect(() => new Function(guard)).not.toThrow();
  });

  it('is part of the page on the dev server, so it cannot be lost on its own', () => {
    for (const html of [index, mobile, pair]) {
      const page = withGuard(html, guard);
      expect(page).toContain(guard);
      expect(page).not.toContain('src="/load-guard.js"');
    }
  });
});
