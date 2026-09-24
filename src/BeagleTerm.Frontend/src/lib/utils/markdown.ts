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

/** Decode base64-encoded code from a data attribute. */
export function decodeCode(encoded: string): string {
  return decodeURIComponent(escape(atob(encoded)));
}

/**
 * Handle click events delegated from a markdown-rendered container.
 * Attach this as an onclick handler on the container element.
 * Returns the action and code if a code-block button was clicked.
 */
export function handleMarkdownClick(
  event: MouseEvent,
): { action: 'copy' | 'insert'; code: string } | null {
  const target = event.target as HTMLElement;
  if (!target.classList.contains('code-btn')) return null;

  const action = target.dataset.action as 'copy' | 'insert' | undefined;
  const encoded = target.dataset.code;
  if (!action || !encoded) return null;

  return { action, code: decodeCode(encoded) };
}
