// @vitest-environment jsdom
import { readFileSync } from 'node:fs';
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL SurfaceChart; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

// Mermaid needs a layout engine happy-dom does not have; what is under test is what the window does
// with mermaid's answer (sanitize, shadow root, error fallback) and that it is loaded only on demand.
const mermaid = vi.hoisted(() => ({
  loads: 0,
  initialize: vi.fn(),
  render: vi.fn<(id: string, text: string) => Promise<{ svg: string }>>()
}));
vi.mock('mermaid', () => {
  mermaid.loads++;
  return { default: { initialize: mermaid.initialize, render: mermaid.render } };
});

import { hydrateRichBlocks, mermaidConfig } from './rich-blocks';
import { renderNoticeMarkdown } from './markdown';
import { darkTheme } from '$lib/theme/themes/dark';
import { lightTheme } from '$lib/theme/themes/light';
import { classicDarkTheme } from '$lib/theme/themes/classic-dark';
import { classicLightTheme } from '$lib/theme/themes/classic-light';

const cleanups: Array<() => void> = [];
afterEach(() => {
  for (const c of cleanups.splice(0)) c();
  document.body.replaceChildren();
  mermaid.render.mockReset();
  mermaid.initialize.mockReset();
});

function body(markdown: string): HTMLElement {
  const el = document.body.appendChild(document.createElement('div'));
  el.innerHTML = renderNoticeMarkdown(markdown);
  cleanups.push(hydrateRichBlocks(el));
  return el;
}

const block = (el: HTMLElement) => el.querySelector<HTMLElement>('.md-rich')!;

describe('chart blocks', () => {
  it('draws the chart surface format with the SurfaceChart component, without loading mermaid', () => {
    const el = body('```chart\n{"type":"bar","y":{"label":"ms"},"series":[{"name":"p95","points":[["mon",3],["tue",5]]}]}\n```');
    expect(block(el).dataset.richState).toBe('drawn');
    expect(el.querySelectorAll('.md-rich-chart svg rect')).toHaveLength(2);
    expect(el.textContent).toContain('ms');
    expect(mermaid.loads).toBe(0);
  });

  it('draws pie and scatter charts', () => {
    const pie = body('```chart\n{"type":"pie","series":[{"name":"tests","points":[["pass",40],["fail",2],["skip",0]]}]}\n```');
    expect(pie.querySelectorAll('svg path.slice')).toHaveLength(2);
    expect(pie.textContent).toContain('pass 95%');
    const scatter = body('```chart\n{"type":"scatter","series":[{"name":"s","points":[[1,2],[3,4],[5,1]]}]}\n```');
    expect(scatter.querySelectorAll('svg circle')).toHaveLength(3);
  });

  it('tells the first three lines apart by hue in every theme', () => {
    const el = body('```chart\n{"type":"line","series":[{"name":"a","points":[[0,1],[1,2]]},{"name":"b","points":[[0,2],[1,3]]},{"name":"c","points":[[0,3],[1,4]]}]}\n```');
    const names = [...el.querySelectorAll('svg path')].map((p) => /var\(--([\w-]+)/.exec(p.getAttribute('stroke')!)![1]);
    expect(names).toHaveLength(3);
    const globalCss = readFileSync('src/styles/global.css', 'utf8');   // vitest imports CSS as nothing
    const hue = (hex: string) => {
      const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16));
      return (Math.atan2(Math.sqrt(3) * (g - b), 2 * r - g - b) * 180) / Math.PI;
    };
    for (const theme of [darkTheme, lightTheme, classicDarkTheme, classicLightTheme]) {
      const tokens = theme.tokens as Record<string, string>;
      const hues = names.map((n) => hue(tokens[n] ?? tokens[new RegExp(`--${n}: var\\(--([\\w-]+)\\)`).exec(globalCss)![1]]));
      for (const [i, j] of [[0, 1], [0, 2], [1, 2]]) {
        const d = Math.abs(hues[i] - hues[j]) % 360;
        expect(Math.min(d, 360 - d), `${theme.id}: ${names[i]} and ${names[j]}`).toBeGreaterThan(40);
      }
    }
  });

  it('shows the error above the source for bad JSON or nothing to chart', () => {
    for (const src of ['{"type": bar', '[1,2]', '{"series":[{"points":[["a","b"]]}]}']) {
      const el = body('```chart\n' + src + '\n```');
      expect(block(el).dataset.richState).toBe('error');
      expect(el.querySelector('.md-rich-error')?.textContent).toMatch(/Could not draw this chart/);
      expect(el.querySelector('.md-rich-source')?.textContent).toBe(src);
    }
  });

  it('writes a hostile label as text', () => {
    const el = body('```chart\n{"type":"bar","series":[{"name":"<img src=x onerror=alert(1)>","points":[["<script>alert(1)</script>",1]]}]}\n```');
    expect(el.querySelector('img, script')).toBeNull();
    expect(el.querySelector('svg rect title')?.textContent).toContain('<img src=x onerror=alert(1)>');
  });

  it('unmounts its charts on cleanup', () => {
    const el = body('```chart\n{"type":"line","series":[{"name":"a","points":[[0,1],[1,2]]}]}\n```');
    expect(el.querySelector('.md-rich-chart svg')).not.toBeNull();
    cleanups.pop()!();
    expect(el.querySelector('.md-rich-chart svg')).toBeNull();
  });
});

describe('mermaid blocks', () => {
  it('renders strict and themed, then shows the sanitized SVG in a shadow root', async () => {
    mermaid.render.mockResolvedValue({
      svg: '<svg id="d1" onload="alert(1)"><rect width="5" height="5"/><text>A</text><script>alert(2)</script></svg>'
    });
    const el = body('```mermaid\ngraph TD; A-->B\n```');
    await vi.waitFor(() => expect(block(el).dataset.richState).toBe('drawn'));
    expect(mermaid.render).toHaveBeenCalledWith(expect.stringMatching(/^notice-mermaid-\d+$/), 'graph TD; A-->B');
    const config = mermaid.initialize.mock.calls[0][0] as Record<string, unknown>;
    expect(config).toMatchObject({ securityLevel: 'strict', startOnLoad: false, theme: 'base', htmlLabels: false });
    expect(config.secure).toEqual(expect.arrayContaining(['securityLevel', 'themeCSS', 'themeVariables', 'htmlLabels']));
    const shadow = el.querySelector('.md-rich-diagram')!.shadowRoot!;
    expect(shadow.querySelector('svg rect')).not.toBeNull();
    expect(shadow.innerHTML).not.toMatch(/onload|<script/);
    // Nothing of the diagram is in the page's own DOM, so its stylesheet cannot reach the page.
    expect(el.querySelector('svg, style')).toBeNull();
  });

  it('shows mermaid\'s error above the source instead of a blank', async () => {
    mermaid.render.mockRejectedValue(new Error('Parse error on line 1: graph TD; A--'));
    const el = body('```mermaid\ngraph TD; A--\n```');
    await vi.waitFor(() => expect(block(el).dataset.richState).toBe('error'));
    expect(el.querySelector('.md-rich-error')?.textContent).toContain('Could not draw this diagram: Parse error on line 1');
    expect(el.querySelector('.md-rich-source')?.textContent).toBe('graph TD; A--');
  });

  it('refuses an SVG that cannot be proven clean, showing the source', async () => {
    mermaid.render.mockResolvedValue({ svg: '<div>not an svg</div>' });
    const el = body('```mermaid\ngraph TD; A-->B\n```');
    await vi.waitFor(() => expect(block(el).dataset.richState).toBe('error'));
    expect(el.querySelector('.md-rich-source')?.textContent).toBe('graph TD; A-->B');
  });

  it('a diagram that lands after cleanup is not drawn', async () => {
    let resolve!: (v: { svg: string }) => void;
    mermaid.render.mockReturnValue(new Promise((r) => { resolve = r; }));
    const el = body('```mermaid\ngraph TD; A-->B\n```');
    await vi.waitFor(() => expect(mermaid.render).toHaveBeenCalled());
    cleanups.pop()!();
    resolve({ svg: '<svg><rect/></svg>' });
    await new Promise((r) => setTimeout(r, 10));
    expect(el.querySelector('.md-rich-diagram')).toBeNull();
  });

  it('takes its colours from the window theme', () => {
    document.documentElement.style.setProperty('--text-primary', '#abcdef');
    document.documentElement.dataset.appearance = 'light';
    const vars = mermaidConfig().themeVariables as Record<string, unknown>;
    expect(vars.primaryTextColor).toBe('#abcdef');
    expect(vars.darkMode).toBe(false);
    document.documentElement.style.removeProperty('--text-primary');
    delete document.documentElement.dataset.appearance;
  });
});
