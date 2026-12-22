// Heavy (reaches markdown.ts, and mermaid on demand): never import this statically from startup
// code. NoticeColumn reaches it through `markdownRenderer.hydrate`, and only for a body that has a
// ```mermaid or ```chart block.
import { loadWithRetry } from './load-retry';
import { mount, unmount } from 'svelte';
import SurfaceChart from '$lib/components/surfaces/SurfaceChart.svelte';
import { parseChart } from './surface-chart';
import { sanitizeDiagramSvg } from './markdown';

/**
 * Draws the `.md-rich` placeholders a notice body left for its ```mermaid and ```chart blocks
 * (markdown.ts `renderNoticeMarkdown`). Each placeholder holds its block's source as text; drawing
 * replaces it, and a block that cannot be drawn shows why above its source — never an empty box.
 *
 * - chart: the JSON of a `chart` surface / published widget chart, drawn by the same SurfaceChart
 *   component, so an agent learns one chart format. Svelte writes every label as text.
 * - mermaid: rendered by mermaid (loaded on the first diagram, kept), securityLevel strict, themed
 *   from the window's colours and redrawn when the theme changes; its SVG is sanitized
 *   (`sanitizeDiagramSvg`) and placed in a shadow root so its stylesheet cannot reach the page.
 */

/** A rendered diagram larger than this is not shown (a source is capped at 20k characters). */
export const MAX_DIAGRAM_SVG_CHARS = 2_000_000;
const MAX_ERROR_CHARS = 400;

type Mermaid = typeof import('mermaid').default;

let mermaidLoad: Promise<Mermaid> | null = null;

function loadMermaid(): Promise<Mermaid> {
  if (!mermaidLoad) {
    mermaidLoad = loadWithRetry(() => import('mermaid')).then((m) => m.default);
    // A failed chunk load is not kept: the next diagram tries again.
    mermaidLoad.catch(() => {
      mermaidLoad = null;
    });
  }
  return mermaidLoad;
}

/** The window's colours, as mermaid's base theme reads them. */
export function mermaidThemeVariables(): Record<string, string | boolean> {
  const root = document.documentElement;
  const css = getComputedStyle(root);
  const dark = root.dataset.appearance !== 'light';
  const v = (slot: string, fallback: string) => css.getPropertyValue(`--${slot}`).trim() || fallback;
  const text = v('text-primary', dark ? '#d4d4d4' : '#1f2328');
  return {
    darkMode: dark,
    background: v('surface-base', dark ? '#1e1e1e' : '#ffffff'),
    primaryColor: v('surface-raised', dark ? '#2a2d2e' : '#f3f4f6'),
    primaryTextColor: text,
    primaryBorderColor: v('accent', '#3b82f6'),
    secondaryColor: v('surface-overlay', dark ? '#252526' : '#e5e7eb'),
    tertiaryColor: v('surface-selected', dark ? '#37373d' : '#dbeafe'),
    lineColor: v('text-muted', dark ? '#9ca3af' : '#57606a'),
    textColor: text,
    fontFamily: 'inherit',
    fontSize: '13px',
  };
}

/**
 * Locked: keys a diagram's own `%%{init}%%` directive may not change. Mermaid's defaults plus the
 * theme (the window sets it) and every label/CSS setting, so a directive can neither inject a
 * stylesheet nor switch labels to HTML.
 */
const LOCKED_KEYS = [
  'secure', 'securityLevel', 'startOnLoad', 'maxTextSize', 'maxEdges', 'suppressErrorRendering', 'dompurifyConfig',
  'theme', 'themeVariables', 'themeCSS', 'fontFamily', 'altFontFamily', 'htmlLabels', 'flowchart', 'look',
];

export function mermaidConfig(): Record<string, unknown> {
  return {
    startOnLoad: false,
    securityLevel: 'strict',
    theme: 'base',
    themeVariables: mermaidThemeVariables(),
    htmlLabels: false,
    flowchart: { htmlLabels: false },
    maxTextSize: 20_000,
    maxEdges: 500,
    suppressErrorRendering: true,
    secure: LOCKED_KEYS,
  };
}

let renderChain: Promise<unknown> = Promise.resolve();
let renderSeq = 0;

/** One diagram to SVG. Serialized: mermaid keeps global state and does not render two at once. */
function renderMermaid(source: string): Promise<string> {
  const run = renderChain.then(async () => {
    const mermaid = await loadMermaid();
    mermaid.initialize(mermaidConfig() as Parameters<Mermaid['initialize']>[0]);
    const id = `notice-mermaid-${++renderSeq}`;
    try {
      const { svg } = await mermaid.render(id, source);
      return svg;
    } finally {
      // Its measuring node, left behind when a render throws.
      document.getElementById(id)?.remove();
      document.getElementById(`d${id}`)?.remove();
    }
  });
  renderChain = run.catch(() => undefined);
  return run;
}

function describe(cause: unknown): string {
  const text = cause instanceof Error ? cause.message : typeof cause === 'string' ? cause : 'unknown error';
  const one = text.trim() || 'unknown error';
  return one.length > MAX_ERROR_CHARS ? `${one.slice(0, MAX_ERROR_CHARS - 1)}…` : one;
}

function sourceBlock(source: string): HTMLElement {
  const pre = document.createElement('pre');
  pre.className = 'md-rich-source';
  const code = document.createElement('code');
  code.textContent = source;
  pre.append(code);
  return pre;
}

function fail(el: HTMLElement, kind: string, why: string, source: string): void {
  const note = document.createElement('p');
  note.className = 'md-rich-error';
  note.setAttribute('role', 'note');
  note.textContent = `Could not draw this ${kind === 'chart' ? 'chart' : 'diagram'}: ${why}`;
  el.replaceChildren(note, sourceBlock(source));
  el.dataset.richState = 'error';
}

const SHADOW_CSS = ':host{display:block;overflow:auto;max-width:100%}svg{max-width:100%;height:auto;display:block}';

function showDiagram(el: HTMLElement, svg: string): void {
  const host = document.createElement('div');
  host.className = 'md-rich-diagram';
  const shadow = host.attachShadow({ mode: 'open' });
  shadow.innerHTML = `<style>${SHADOW_CSS}</style>${svg}`;
  el.replaceChildren(host);
  el.dataset.richState = 'drawn';
}

/** Draws every placeholder under `root`. Returns the cleanup (unmounts charts, stops redraws). */
export function hydrateRichBlocks(root: HTMLElement): () => void {
  let live = true;
  const charts: Array<Record<string, unknown>> = [];
  const diagrams = new Map<HTMLElement, string>();

  const drawDiagram = (el: HTMLElement, source: string) => {
    el.dataset.richState = el.dataset.richState === 'drawn' ? 'drawn' : 'loading';
    renderMermaid(source).then(
      (svg) => {
        if (!live) return;
        const clean = svg.length <= MAX_DIAGRAM_SVG_CHARS ? sanitizeDiagramSvg(svg) : null;
        if (clean === null) fail(el, 'mermaid', 'the diagram could not be shown safely.', source);
        else showDiagram(el, clean);
      },
      (cause: unknown) => {
        if (live) fail(el, 'mermaid', describe(cause), source);
      },
    );
  };

  const drawChart = (el: HTMLElement, source: string) => {
    let data: unknown;
    try {
      data = JSON.parse(source);
    } catch (cause) {
      fail(el, 'chart', `it is not valid JSON (${describe(cause)}).`, source);
      return;
    }
    if (!data || typeof data !== 'object' || Array.isArray(data)) {
      fail(el, 'chart', 'a chart block is one JSON object: {"type": "bar", "series": [{"name": …, "points": [[x, y], …]}]}.', source);
      return;
    }
    if (!parseChart(data as Record<string, unknown>)) {
      fail(el, 'chart', 'nothing to chart. Give "series": [{"name": …, "points": [[x, y], …]}] with numeric y values (a pie needs positive ones).', source);
      return;
    }
    const target = document.createElement('div');
    target.className = 'md-rich-chart';
    el.replaceChildren(target);
    charts.push(mount(SurfaceChart, { target, props: { data: data as Record<string, unknown> } }) as Record<string, unknown>);
    el.dataset.richState = 'drawn';
  };

  for (const el of root.querySelectorAll<HTMLElement>('.md-rich[data-rich]')) {
    if (el.dataset.richState) continue;
    const source = el.querySelector('.md-rich-source')?.textContent ?? '';
    if (el.dataset.rich === 'chart') drawChart(el, source);
    else if (el.dataset.rich === 'mermaid') {
      diagrams.set(el, source);
      drawDiagram(el, source);
    }
  }

  // Mermaid bakes colours into its SVG: follow a theme change (the appearance, or a theme's tokens
  // on :root) by drawing again. Charts use the CSS variables and follow on their own.
  let observer: MutationObserver | null = null;
  let redraw: ReturnType<typeof setTimeout> | null = null;
  if (diagrams.size && typeof MutationObserver !== 'undefined') {
    observer = new MutationObserver(() => {
      if (redraw) clearTimeout(redraw);
      redraw = setTimeout(() => {
        redraw = null;
        if (live) for (const [el, source] of diagrams) drawDiagram(el, source);
      }, 150);
    });
    observer.observe(document.documentElement, { attributes: true, attributeFilter: ['data-appearance', 'style'] });
  }

  return () => {
    live = false;
    observer?.disconnect();
    if (redraw) clearTimeout(redraw);
    for (const chart of charts.splice(0)) unmount(chart);
  };
}
