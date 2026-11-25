// Heavy (marked + KaTeX + its CSS + DOMPurify): never import this statically from startup code.
// Chats reach it through `markdown-renderer.svelte.ts`, which loads it on first use.
import { Marked, type MarkedExtension, type TokenizerExtension, type RendererExtension } from 'marked';
import katex from 'katex';
import 'katex/dist/katex.min.css';
// Pinned to 3.4.7 (see package.json) — DOMPurify >=3.4.8 changed its detached-node handling in
// a way that happy-dom (this repo's `@vitest-environment` for DOM tests) does not implement
// correctly: sanitizing any HTML with a nested element (e.g. marked's own `<p><a href="...">`)
// silently stops mid-walk and leaves everything after the nesting point, attributes included,
// completely unsanitized in tests — while behaving correctly in a real browser. Bumping this
// past 3.4.7 will not break production, but will make `markdown.test.ts`'s XSS assertions pass
// spuriously against unsanitized output. Re-verify against happy-dom before upgrading.
import DOMPurify from 'dompurify';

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

const mathInlineExtension: TokenizerExtension & RendererExtension = {
  name: 'mathInline',
  level: 'inline',
  start(src) {
    return src.indexOf('$');
  },
  tokenizer(src) {
    // Match $...$ but not $$...$$ (display math) and not escaped \$
    const match = src.match(/^\$([^\$\n]+?)\$/);
    if (match) {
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
  });
}

/** Render markdown to HTML with KaTeX math and task lists, sanitized for `{@html}`. */
export function renderMarkdown(content: string): string {
  const html = marked.parse(content, { async: false }) as string;
  return sanitizeHtml(html);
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

// --- Surfaces (docs/features/surfaces.md) ---
//
// A surface's markdown comes from a program, not from the user: held to the document rules, and
// stricter still. Raw HTML is never markup — it renders as the text it is (a program that wants
// HTML posts a sandboxed `frame`) — no image loads, and heading ids are not emitted, so two
// surfaces on one page cannot collide or be targeted.

const surfaceMarked = new Marked(
  {
    gfm: true,
    breaks: false,
    renderer: {
      html({ text }) {
        return escapeHtml(text);
      },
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
    },
  },
  { extensions: [mathDisplayExtension, mathInlineExtension] },
);

/** Render a surface's markdown to sanitized HTML; escaped source when it cannot be proven clean. */
export function renderSurfaceMarkdown(content: string): string {
  const html = surfaceMarked.parse(content, { async: false }) as string;
  const clean = sanitizeDocument(html);
  if (clean === null) return `<pre class="markdown-refused">${escapeHtml(content)}</pre>`;
  return resolveImages(clean, undefined).html;
}

export { decodeCode, handleMarkdownClick } from './markdown-actions';
