// Heavy (marked + KaTeX + its CSS + DOMPurify): never import this statically from startup code.
// Chats reach it through `markdown-renderer.svelte.ts`, which loads it on first use.
import { count, full, moment } from '$lib/utils/formats.svelte';
import { linkedInstant } from '$lib/utils/time-link';
import { Marked, type MarkedExtension, type TokenizerExtension, type RendererExtension, type Tokens } from 'marked';
import katex from 'katex';
import 'katex/dist/katex.min.css';
// Pinned exactly (see package.json). Its tests run under jsdom, never happy-dom (the default
// `@vitest-environment` for DOM tests here): since DOMPurify 3.4.8, sanitizing any HTML with a nested
// element (e.g. marked's own `<p><a href="...">`) under happy-dom silently stops mid-walk and returns
// everything after the nesting point unsanitized, while a real browser and jsdom are fine (happy-dom
// issues #2182 and #2310, still open in 21.0.4). That held this pin at 3.4.7 until 3.5.0's security
// fixes. Any test file whose assertions go through DOMPurify must say `@vitest-environment jsdom`;
// `markdown.test.ts`'s "sanitizes what follows a nested element" fails if the walk stops early.
import DOMPurify from 'dompurify';
import { linkifyOutput } from './agent-path-links';
import { fenceBareTrees, looksLikeTreeOutput, renderTree } from './md-tree';

// --- KaTeX extensions for marked ---

const mathDisplayExtension: TokenizerExtension & RendererExtension = {
  name: 'mathDisplay',
  level: 'block',
  start(src) {
    return src.indexOf('$$');
  },
  tokenizer(src) {
    const match = src.match(/^\$\$([\s\S]+?)\$\$/);
    if (match) {
      return { type: 'mathDisplay', raw: match[0], text: match[1].trim() };
    }
  },
  renderer(token) {
    try {
      return `<div class="math-display">${katex.renderToString(token.text, { displayMode: true, throwOnError: false })}</div>`;
    } catch {
      return `<div class="math-display math-error"><code>${escapeHtml(token.text)}</code></div>`;
    }
  },
};

/** "20K for the first and 30": an amount and then prose, between the dollar signs of two prices. */
const PRICE_THEN_WORDS = /^\d[\d.,]*[kKmMbB]?\s+[A-Za-z]{2,}/;

const mathInlineExtension: TokenizerExtension & RendererExtension = {
  name: 'mathInline',
  level: 'inline',
  start(src) {
    return src.indexOf('$');
  },
  tokenizer(src) {
    // Match $...$ but not $$...$$ (display math) and not escaped \$. As pandoc has it, no space stands inside either
    // dollar and no digit after the last one: in "$55 order drops to $49.50" they are prices.
    const match = src.match(/^\$(?!\s)([^\$\n]+?)(?<!\s)\$(?!\d)/);
    if (match && !PRICE_THEN_WORDS.test(match[1])) {
      return { type: 'mathInline', raw: match[0], text: match[1].trim() };
    }
  },
  renderer(token) {
    try {
      return katex.renderToString(token.text, { displayMode: false, throwOnError: false });
    } catch {
      return `<code class="math-error">${escapeHtml(token.text)}</code>`;
    }
  },
};

// --- Task list extension ---

const taskListExtension: MarkedExtension = {
  renderer: {
    listitem({ text, task, checked }) {
      if (task) {
        const checkbox = checked
          ? '<input type="checkbox" checked disabled />'
          : '<input type="checkbox" disabled />';
        return `<li class="task-list-item">${checkbox} ${text}</li>\n`;
      }
      return false; // fallback to default
    },
  },
};

// --- Build marked instance ---

const marked = new Marked(
  {
    breaks: true,
    gfm: true,
    renderer: {
      code({ text, lang }) {
        const encoded = btoa(unescape(encodeURIComponent(text)));
        const langLabel = lang ? `<span class="code-lang">${escapeHtml(lang)}</span>` : '';
        return `<div class="code-block">
          <div class="code-toolbar">
            ${langLabel}
            <button class="code-btn" data-action="copy" data-code="${encoded}">Copy</button>
            <button class="code-btn" data-action="insert" data-code="${encoded}">Insert</button>
          </div>
          <pre><code>${escapeHtml(text)}</code></pre>
        </div>`;
      },
    },
  },
  { extensions: [mathDisplayExtension, mathInlineExtension] },
  taskListExtension,
  {
    walkTokens(token) {
      // Markdown reads the `\.` in `C:\repo\.claude\x.md` as an escaped dot and drops the separator.
      if (token.type !== 'link') return;
      const drivePath = token.raw.match(/\]\(<?([A-Za-z]:\\[^<>()]*)>?\)$/)?.[1];
      if (drivePath) (token as Tokens.Link).href = drivePath;
    },
  },
);

function escapeHtml(text: string): string {
  return text
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

/**
 * Sanitizes rendered markdown HTML before it reaches `{@html}`.
 *
 * `marked` does not sanitize its output, and the raw HTML is untrusted: it can carry an
 * assistant's own text back through `{@html}` verbatim (`AiChat.svelte`), including anything
 * a prompt injection or a pasted-in document convinces the model to emit. DOMPurify strips
 * `<script>`, inline event handlers, and `javascript:`/`data:` URLs by default.
 *
 * The KaTeX and MathML profiles must be enabled explicitly — DOMPurify's default profile is
 * HTML only, so without them every `<math>`/`<semantics>`/`<annotation>` element KaTeX emits
 * (`mathDisplayExtension`/`mathInlineExtension` above) would be stripped as unknown, silently
 * breaking every rendered equation. `data-*` attributes (the code-block toolbar's
 * `data-action`/`data-code`) and `class`/`style` (KaTeX's inline positioning) are part of
 * DOMPurify's default HTML profile already, so they need no extra allowlisting.
 */
function sanitizeHtml(html: string): string {
  return DOMPurify.sanitize(html, {
    USE_PROFILES: { html: true, mathMl: true, svg: true, svgFilters: true },
    // A form's submit is a navigation of the window, and an SVG animation can change a link's address
    // after it was judged. Task boxes are inputs outside any form, and stay.
    FORBID_TAGS: ['form', 'animate', 'set'],
    FORBID_ATTR: ['form', 'formaction', 'formtarget', 'ping', 'target'],
  });
}

/**
 * Render an agent's markdown to HTML with KaTeX math, task lists and links to its files, sanitized for `{@html}`.
 * Links are made in an inert `<template>` before sanitizing: the sanitizer would drop a destination like `C:\x` or
 * `file.ts:12` as an unknown scheme, and it stays the last step, so nothing is parsed again after it was judged.
 */
export function renderMarkdown(content: string): string {
  const template = document.createElement('template');
  template.innerHTML = marked.parse(content, { async: false }) as string;
  linkifyOutput(template.content);
  return sanitizeHtml(template.innerHTML);
}

// --- Documents (the /view Markdown viewer) ---
//
// A document is a file from a host, not a chat message, and it is held to a stricter rule: it
// renders as a document (no `breaks`, headings carry ids for `#fragment` links), its code blocks
// offer Copy but never Insert (a file must not type into the prompt), and nothing in it may load
// or reach anything on its own. Forms, frames, plugins, styles and media are removed; inline
// `style` that fetches (`url(...)`) is dropped; `srcset` is dropped so `src` is the only way an
// image loads, and the caller decides what `src` becomes (a remote image is not fetched); links
// keep their href only for the viewer's click handler, which never lets one navigate the window.

/** GitHub's heading anchor rule: lowercased, punctuation dropped, spaces to hyphens. */
function slugify(text: string): string {
  return text
    .toLowerCase()
    .replace(/<[^>]*>/g, '')
    .replace(/[^\p{L}\p{N}\s_-]/gu, '')
    .trim()
    .replace(/\s/g, '-');
}

/** Heading ids are prefixed so a document cannot clobber an app id or a DOM global. */
export const DOCUMENT_ID_PREFIX = 'md-';

let headingSlugs = new Map<string, number>();

function uniqueSlug(text: string): string {
  const base = slugify(text) || 'section';
  const seen = headingSlugs.get(base) ?? 0;
  headingSlugs.set(base, seen + 1);
  return seen === 0 ? base : `${base}-${seen}`;
}

const documentMarked = new Marked(
  {
    gfm: true,
    breaks: false,
    renderer: {
      code({ text, lang }) {
        const encoded = btoa(unescape(encodeURIComponent(text)));
        const langLabel = lang ? `<span class="code-lang">${escapeHtml(lang)}</span>` : '';
        return `<div class="code-block">
          <div class="code-toolbar">
            ${langLabel}
            <button class="code-btn" data-action="copy" data-code="${encoded}">Copy</button>
          </div>
          <pre><code>${escapeHtml(text)}</code></pre>
        </div>`;
      },
      heading({ tokens, depth, text }) {
        const id = DOCUMENT_ID_PREFIX + uniqueSlug(text);
        return `<h${depth} id="${escapeHtml(id)}">${this.parser.parseInline(tokens)}</h${depth}>\n`;
      },
      // A task box is a picture of state, not a control: documents allow no form elements.
      checkbox({ checked }) {
        return `<span class="task-box${checked ? ' checked' : ''}" role="img" aria-label="${checked ? 'done' : 'not done'}">${checked ? '\u2611' : '\u2610'}</span> `;
      },
    },
  },
  { extensions: [mathDisplayExtension, mathInlineExtension] },
);

const DOCUMENT_FORBID_TAGS = [
  'style', 'form', 'input', 'textarea', 'select', 'option', 'iframe', 'frame', 'frameset',
  'object', 'embed', 'applet', 'link', 'meta', 'base', 'video', 'audio', 'source', 'track',
  'picture', 'portal', 'dialog', 'template', 'foreignobject', 'animate', 'set',
];
const DOCUMENT_FORBID_ATTR = ['srcset', 'formaction', 'ping', 'autofocus', 'target', 'background', 'poster'];

type Purifier = ReturnType<typeof DOMPurify>;
let documentPurifier: Purifier | null = null;

/**
 * A purifier of its own, so the document rules (and their hook) never touch the chats' sanitizer.
 * Built on first use: it needs a DOM, which only exists in the page.
 */
function documentPurify(): Purifier {
  if (documentPurifier) return documentPurifier;
  const purifier = DOMPurify(window);
  purifier.addHook('afterSanitizeAttributes', (node) => {
    if (node.nodeType !== 1) return;
    const el = node as Element;
    const style = el.getAttribute('style');
    if (style && /url\s*\(|expression\s*\(|@import/i.test(style)) el.removeAttribute('style');
    const tag = el.tagName.toLowerCase();
    if (tag === 'a') {
      el.setAttribute('rel', 'noopener noreferrer');
      const href = el.getAttribute('href');
      if (href && !el.getAttribute('title')) el.setAttribute('title', href);
    } else if (tag !== 'img' && (el.hasAttribute('href') || el.hasAttribute('xlink:href'))) {
      // SVG <use>/<image> and friends: only an in-document reference survives.
      for (const name of ['href', 'xlink:href']) {
        const value = el.getAttribute(name);
        if (value !== null && !value.startsWith('#')) el.removeAttribute(name);
      }
    }
  });
  documentPurifier = purifier;
  return purifier;
}

/**
 * Sanitizing a sanitized document must change nothing. A browser settles in two passes; the cap
 * is generous because happy-dom (the unit-test DOM) stops DOMPurify's walk at each removal, so a
 * test fixture full of hostile markup needs one pass per element it removes.
 */
const MAX_SANITIZE_PASSES = 32;

/**
 * Sanitize until the output is stable. In a browser the second pass is a no-op that confirms the
 * first (DOMPurify's output must be a fixed point; one that is not is the shape of a mutation-XSS
 * reparse). A document that never settles, or a DOM DOMPurify cannot run on, is refused — the
 * caller gets null and shows the source as text. Never returns unsanitized markup.
 */
function sanitizeDocument(html: string): string | null {
  const purifier = documentPurify();
  if (!purifier.isSupported) return null;
  let current = html;
  for (let pass = 0; pass < MAX_SANITIZE_PASSES; pass++) {
    const next = purifier.sanitize(current, {
      USE_PROFILES: { html: true, mathMl: true, svg: true },
      FORBID_TAGS: DOCUMENT_FORBID_TAGS,
      FORBID_ATTR: DOCUMENT_FORBID_ATTR,
    }) as unknown as string;
    if (next === current) return next;
    current = next;
  }
  return null;
}

/**
 * Decides every image's `src` in already-sanitized markup, in an inert `<template>` (nothing in
 * one loads or runs). After sanitizing, so a rewritten URL is never itself re-judged, and so the
 * document cannot pre-mark an image as "already rewritten".
 */
function resolveImages(html: string, image: ((src: string) => string | null) | undefined): RenderedDocument {
  const template = document.createElement('template');
  template.innerHTML = html;
  let blockedImages = 0;
  for (const el of template.content.querySelectorAll('img')) {
    const src = el.getAttribute('src') ?? '';
    const rewritten = src && image ? image(src) : null;
    if (rewritten) {
      el.setAttribute('src', rewritten);
      el.setAttribute('loading', 'lazy');
      el.setAttribute('referrerpolicy', 'no-referrer');
    } else {
      el.removeAttribute('src');
      el.classList.add('md-image-blocked');
      if (src) el.setAttribute('title', src);
      if (!el.getAttribute('alt')) el.setAttribute('alt', src ? `image: ${src}` : 'image');
      blockedImages++;
    }
  }
  return { html: template.innerHTML, blockedImages };
}

export interface RenderedDocument {
  html: string;
  /** Images that were not loaded (remote, or a `src` the caller would not resolve). */
  blockedImages: number;
}

/**
 * Render a Markdown DOCUMENT (a file the viewer opened) to sanitized HTML, KaTeX math included.
 * `image` decides what each image's `src` becomes; null (or no `image`) leaves it unloaded.
 * If the markup cannot be proven clean, the document is shown as escaped source instead.
 */
export function renderDocument(
  content: string, options: { image?: (src: string) => string | null } = {}
): RenderedDocument {
  headingSlugs = new Map();
  const html = documentMarked.parse(content, { async: false }) as string;
  const clean = sanitizeDocument(html);
  if (clean === null) return { html: `<pre class="markdown-refused">${escapeHtml(content)}</pre>`, blockedImages: 0 };
  return resolveImages(clean, options.image);
}

// --- Moments in a body ---
//
// `[Wed 1:55 PM CST](time:2026-12-23T19:55:00Z)`: the sender's words are for a plain terminal, and
// for a window without this rule (it drops the unknown scheme and keeps the words). This window says
// the moment in the reader's own zone and formats instead, with the zone on hover.

/** The `<time>` for a `time:` link; false (marked's own link) for any other, or for no real moment. */
function momentLink(href: string): string | false {
  const at = linkedInstant(href);
  if (at === null) return false;
  return `<time datetime="${new Date(at).toISOString()}" title="${escapeHtml(full(at))}">${escapeHtml(moment(at, Date.now()))}</time>`;
}

// --- Surfaces (docs/features/surfaces.md) ---
//
// A surface's markdown comes from a program, not from the user: held to the document rules, and
// stricter still. Raw HTML is never markup — it renders as the text it is (a program that wants
// HTML posts a sandboxed `frame`) — no image loads, and heading ids are not emitted, so two
// surfaces on one page cannot collide or be targeted.

/** How a program's code blocks and task boxes are drawn. */
const strictParts: NonNullable<MarkedExtension['renderer']> = {
  code({ text, lang }) {
    const encoded = btoa(unescape(encodeURIComponent(text)));
    const langLabel = lang ? `<span class="code-lang">${escapeHtml(lang)}</span>` : '';
    return `<div class="code-block">
      <div class="code-toolbar">
        ${langLabel}
        <button class="code-btn" data-action="copy" data-code="${encoded}">Copy</button>
      </div>
      <pre><code>${escapeHtml(text)}</code></pre>
    </div>`;
  },
  checkbox({ checked }) {
    return `<span class="task-box${checked ? ' checked' : ''}" role="img" aria-label="${checked ? 'done' : 'not done'}">${checked ? '\u2611' : '\u2610'}</span> `;
  },
};

const surfaceMarked = new Marked(
  {
    gfm: true,
    breaks: false,
    renderer: {
      html({ text }) {
        return escapeHtml(text);
      },
      link({ href }) {
        return momentLink(href);
      },
      ...strictParts,
    },
  },
  { extensions: [mathDisplayExtension, mathInlineExtension] },
);

/** Render a surface's markdown to sanitized HTML; escaped source when it cannot be proven clean. */
export function renderSurfaceMarkdown(content: string): string {
  const html = surfaceMarked.parse(content, { async: false }) as string;
  const clean = sanitizeDocument(html);
  if (clean === null) return `<pre class="markdown-refused">${escapeHtml(content)}</pre>`;
  return wrapTables(resolveImages(clean, undefined).html);
}

// --- Plans (components/ai/PlanCard.svelte) ---
//
// The user approves a plan by reading it, so formatting may leave nothing of it out: no formulas (between two dollar signs
// stand shell variables), and a link, a picture or a link's definition is the text it was written as, with where it goes.

const planMarked = new Marked({
  gfm: true,
  breaks: true,
  renderer: {
    ...strictParts,
    html: ({ text }) => escapeHtml(text),
    link: ({ raw, text, href }) => (text === href ? false : escapeHtml(raw)),
    image: ({ raw }) => escapeHtml(raw),
  },
  tokenizer: { def: () => undefined },
});

/** Its letters and digits, in order: what formatting must not lose. */
const lettersOf = (text: string): string => text.replace(/[^\p{L}\p{N}]+/gu, '');

/** Of Markdown, without what a list draws itself: numbers and task boxes. */
const withoutListMarks = (text: string): string =>
  text.replace(/^[ \t>]*(?:(?:[-+*]|\d+[.)])[ \t]+)*(?:\[[ xX]\][ \t]+)?/gm, '');

/** A plan as sanitized HTML, or null when its formatted form would leave out some of what is written: show it as it is. */
export function renderPlan(content: string): string | null {
  const html = (planMarked.parse(content, { async: false }) as string)
    // `&#x202e;` stays what it is written as: the browser would make the hidden character of it.
    .replace(/&(?!(?:amp|lt|gt|quot|#39);)/g, '&amp;');
  const clean = sanitizeDocument(html);
  if (clean === null) return null;
  const drawn = document.createElement('template');
  drawn.innerHTML = clean;
  for (const button of drawn.content.querySelectorAll('.code-btn')) button.remove();
  const has = lettersOf(drawn.content.textContent ?? '');
  let at = 0;
  for (const letter of lettersOf(withoutListMarks(content))) {
    at = has.indexOf(letter, at);
    if (at < 0) return null;
    at += letter.length;
  }
  return wrapTables(resolveImages(clean, undefined).html);
}

/**
 * Puts each table in a box of its own (`.md-table`), so a table may be wider than the text around it, which
 * keeps its measure. Runs on sanitized output, where a
 * `<table` can only be one markdown drew: raw HTML was escaped to text before it got here.
 */
export function wrapTables(html: string): string {
  return html.replace(/<table(?=[\s>])/g, '<div class="md-table"><table').replace(/<\/table>/g, '</table></div>');
}

// --- Rich bodies: notices and questions (components/rich/RichBody.svelte) ---
//
// A notice body comes from an agent: untrusted, held to the surface rules (raw HTML is text, no
// heading ids, every element through the document sanitizer), with two things more. Images load
// when their source is https: or a data: image — never http:, a relative path or a host file — and
// never send a referrer. And some fenced blocks are drawn rather than listed:
//
// - ```tree, and `tree` command output (fenced with no language, or pasted bare): a collapsible
//   file tree, drawn here (md-tree.ts) and sanitized with the rest;
// - ```mermaid and ```chart: left as their source inside a `.md-rich` placeholder, which the
//   window draws after the HTML is on the page (rich-blocks.ts, loaded only when a body has one),
//   so a body without one never loads mermaid, and a block that cannot be drawn still reads.
//
// At most NOTICE_MAX_RICH_BLOCKS are drawn per body, each source bounded; the rest stay code.

export const NOTICE_MAX_RICH_BLOCKS = 8;
export const NOTICE_MAX_RICH_SOURCE: Record<'mermaid' | 'chart', number> = { mermaid: 20_000, chart: 32 * 1024 };

/** Bounds a caller may tighten (never widen past the defaults) for one render. */
export interface RichBlockLimits {
  /** Diagrams and charts drawn; the rest stay code. Default and ceiling NOTICE_MAX_RICH_BLOCKS. */
  maxBlocks?: number;
  /** Characters in one block's source. Default and ceiling NOTICE_MAX_RICH_SOURCE per kind. */
  maxSourceChars?: number;
  /**
   * False: only inline data: images load, never an https: one. A Program Question body must not fetch anything
   * (fetching tells a server when the user looked); other posts keep loading https: images.
   */
  remoteImages?: boolean;
}

let noticeRichBlocks = 0;
let noticeLimits: Required<Omit<RichBlockLimits, 'remoteImages'>> | null = null;

function noticeCodeBlock(text: string, lang: string | undefined, note: string | null = null): string {
  const encoded = btoa(unescape(encodeURIComponent(text)));
  const langLabel = lang ? `<span class="code-lang">${escapeHtml(lang)}</span>` : '';
  const noteHtml = note ? `<p class="md-rich-note">${escapeHtml(note)}</p>` : '';
  return `<div class="code-block">
          <div class="code-toolbar">
            ${langLabel}
            <button class="code-btn" data-action="copy" data-code="${encoded}">Copy</button>
          </div>
          <pre><code>${escapeHtml(text)}</code></pre>
        </div>${noteHtml}`;
}

function noticeRichBlock(kind: 'mermaid' | 'chart', text: string): string {
  const cap = Math.min(NOTICE_MAX_RICH_SOURCE[kind], noticeLimits?.maxSourceChars ?? Infinity);
  const maxBlocks = Math.min(NOTICE_MAX_RICH_BLOCKS, noticeLimits?.maxBlocks ?? Infinity);
  if (text.length > cap) return noticeCodeBlock(text, kind, `Not drawn: a ${kind} block is limited to ${count(cap)} characters.`);
  if (noticeRichBlocks >= maxBlocks) {
    return noticeCodeBlock(text, kind, `Not drawn: at most ${maxBlocks} diagrams and charts are drawn here.`);
  }
  noticeRichBlocks++;
  return `<div class="md-rich" data-rich="${kind}"><pre class="md-rich-source"><code>${escapeHtml(text)}</code></pre></div>`;
}

const noticeMarked = new Marked(
  {
    gfm: true,
    breaks: false,
    renderer: {
      html({ text }) {
        return escapeHtml(text);
      },
      link({ href }) {
        return momentLink(href);
      },
      code({ text, lang }) {
        const language = (lang ?? '').trim().split(/\s+/)[0].toLowerCase();
        if (language === 'mermaid' || language === 'chart') return noticeRichBlock(language, text);
        if (language === 'tree' || (['', 'text', 'txt', 'plain'].includes(language) && looksLikeTreeOutput(text))) return renderTree(text);
        return noticeCodeBlock(text, lang);
      },
      checkbox({ checked }) {
        return `<span class="task-box${checked ? ' checked' : ''}" role="img" aria-label="${checked ? 'done' : 'not done'}">${checked ? '☑' : '☐'}</span> `;
      },
    },
  },
  { extensions: [mathDisplayExtension, mathInlineExtension] },
);

const NOTICE_DATA_IMAGE = /^data:image\/(?:png|jpe?g|gif|webp|avif|bmp|svg\+xml);base64,[a-z0-9+/=\s]+$/i;

/** What a notice image's `src` becomes: itself when https: or a data: image, otherwise not loaded. */
export function noticeImageSource(src: string): string | null {
  const value = src.trim();
  if (NOTICE_DATA_IMAGE.test(value)) return value;
  try {
    return new URL(value).protocol === 'https:' ? value : null;
  } catch {
    return null;
  }
}

/** A notice image source that never fetches: an inline data: image only. */
export function inlineImageSource(src: string): string | null {
  const value = src.trim();
  return NOTICE_DATA_IMAGE.test(value) ? value : null;
}

/** Render a notice body to sanitized HTML; escaped source when it cannot be proven clean. */
export function renderNoticeMarkdown(content: string, limits: RichBlockLimits = {}): string {
  noticeRichBlocks = 0;
  noticeLimits = {
    maxBlocks: Math.max(0, Math.floor(limits.maxBlocks ?? NOTICE_MAX_RICH_BLOCKS)),
    maxSourceChars: Math.max(0, Math.floor(limits.maxSourceChars ?? Infinity)),
  };
  let html: string;
  try {
    html = noticeMarked.parse(fenceBareTrees(content), { async: false }) as string;
  } finally {
    noticeLimits = null;
  }
  const clean = sanitizeDocument(html);
  if (clean === null) return `<pre class="markdown-refused">${escapeHtml(content)}</pre>`;
  return resolveImages(clean, limits.remoteImages === false ? inlineImageSource : noticeImageSource).html;
}

// --- Diagram SVG (a drawn ```mermaid block) ---
//
// Mermaid renders with securityLevel strict and sanitizes its own labels, but its output is still
// made from an agent's text, so it is held to the document sanitizer too, with two allowances a
// diagram needs: its own <style> (scoped to the diagram's id, and the window puts the SVG in a
// shadow root besides, so no rule can reach the page) and <foreignObject>, which some diagram
// kinds use for labels. Anything that fetches is removed: <image>, a non-fragment href (an <a>
// keeps its children and loses its link), a url() that is not `#id`, @import.

const FETCHING_CSS = /@import|url\s*\(\s*(?!['"]?\s*#)|expression\s*\(/i;

const DIAGRAM_FORBID_TAGS = [
  ...DOCUMENT_FORBID_TAGS.filter((t) => t !== 'style' && t !== 'foreignobject'),
  'image', 'script',
];
let diagramPurifier: Purifier | null = null;

function diagramPurify(): Purifier {
  if (diagramPurifier) return diagramPurifier;
  const purifier = DOMPurify(window);
  purifier.addHook('uponSanitizeElement', (node, data) => {
    if (data.tagName === 'style' && FETCHING_CSS.test(node.textContent ?? '')) node.textContent = '';
  });
  purifier.addHook('afterSanitizeAttributes', (node) => {
    if (node.nodeType !== 1) return;
    const el = node as Element;
    const style = el.getAttribute('style');
    if (style && FETCHING_CSS.test(style)) el.removeAttribute('style');
    for (const name of ['href', 'xlink:href']) {
      const value = el.getAttribute(name);
      if (value !== null && !value.startsWith('#')) el.removeAttribute(name);
    }
    for (const attr of [...el.attributes]) {
      if (/^(?:fill|stroke|filter|clip-path|mask|marker-(?:start|mid|end))$/i.test(attr.name) && FETCHING_CSS.test(attr.value)) {
        el.removeAttribute(attr.name);
      }
    }
  });
  diagramPurifier = purifier;
  return purifier;
}

/** A rendered diagram's SVG, sanitized; null when it cannot be proven clean (show the source). */
export function sanitizeDiagramSvg(svg: string): string | null {
  const purifier = diagramPurify();
  if (!purifier.isSupported) return null;
  let current = svg;
  for (let pass = 0; pass < MAX_SANITIZE_PASSES; pass++) {
    const next = purifier.sanitize(current, {
      USE_PROFILES: { html: true, svg: true, svgFilters: true },
      ADD_TAGS: ['foreignobject', 'style'],
      FORBID_TAGS: DIAGRAM_FORBID_TAGS,
      FORBID_ATTR: DOCUMENT_FORBID_ATTR,
    }) as unknown as string;
    if (next === current) return /<svg[\s>]/i.test(next) ? next : null;
    current = next;
  }
  return null;
}

export { decodeCode, handleMarkdownClick } from './markdown-actions';
