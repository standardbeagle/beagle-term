// @vitest-environment jsdom
import { describe, expect, it } from 'vitest';
import { renderMarkdown, decodeCode, renderDocument } from './markdown';

describe('renderMarkdown sanitization', () => {
  it('strips an onerror handler from an injected img tag', () => {
    const html = renderMarkdown('<img src=x onerror=alert(1)>');
    expect(html).not.toContain('onerror');
    expect(html.toLowerCase()).not.toContain('alert(1)');
  });

  it('strips a raw script tag entirely', () => {
    const html = renderMarkdown('<script>alert(1)</script>');
    expect(html).not.toContain('<script');
    expect(html).not.toContain('alert(1)');
  });

  it('keeps no form, nor what gives a button or link a destination of its own', () => {
    const html = renderMarkdown('<form action="https://example.com/"><input name="q"><button formaction="https://example.com/">go</button></form>\n\n'
      + '<svg><a href="#x"><animate attributeName="href" to="https://example.com/"/><set attributeName="href" to="https://example.com/"/><text>t</text></a></svg>');
    expect(html).not.toMatch(/<form|formaction|<animate|<set|example\.com/i);
    expect(renderMarkdown('- [x] done')).toContain('type="checkbox"');
  });

  it('neutralises a javascript: URL in a markdown link', () => {
    const html = renderMarkdown('[x](javascript:alert(1))');
    expect(html.toLowerCase()).not.toContain('javascript:');
  });

  it('escapes a malicious fence lang instead of injecting it as markup', () => {
    const html = renderMarkdown('```"><img src=x onerror=alert(1)>\nconst x = 1;\n```');
    // No live <img> tag was created from the lang string — it survives only as
    // inert, HTML-escaped text (the literal word "onerror" appearing in that
    // escaped text is expected and harmless; it is not a live attribute).
    expect(html).not.toContain('<img');
    expect(html).toContain('&lt;img');
    expect(html).toContain('&gt;');
  });

  // The canary for markdown.ts's DOMPurify note: under a DOM that mishandles DOMPurify's walk, the
  // sanitizer stops at the first nested element and returns everything after it untouched. Every
  // attack here comes AFTER a nested element (marked's own `<p><a>`, and an explicit nest), so the
  // assertions only hold if the walk really reaches the end.
  it('sanitizes what follows a nested element, not only what precedes it', () => {
    const html = renderMarkdown(
      '[ok](https://example.com) text\n\n<div><span><b>n</b></span></div>\n\n<img src=x onerror=alert(1)>\n\n<a href="javascript:alert(2)">y</a><script>alert(3)</script>',
    );
    expect(html).toContain('href="https://example.com"');
    expect(html).toContain('<b>n</b>');
    expect(html).not.toContain('onerror');
    expect(html.toLowerCase()).not.toContain('javascript:');
    expect(html).not.toContain('<script');
    expect(html).not.toMatch(/alert\([123]\)/);
  });

  it('keeps a code block with a working copy/insert toolbar', () => {
    const html = renderMarkdown('```js\nconst x = 1;\n```');
    expect(html).toContain('class="code-block"');
    expect(html).toContain('data-action="copy"');
    expect(html).toContain('data-action="insert"');

    const match = html.match(/data-code="([^"]+)"/);
    expect(match).not.toBeNull();
    expect(decodeCode(match![1])).toBe('const x = 1;');
  });

  it.each([
    'A $55 order with FOLD10 drops to $49.50.',
    'It costs $20K for the first and $30K for the second.',
    'Between $5 and $10, or $ 3 $.'
  ])('leaves prices as they are: %s', (text) => {
    const out = renderMarkdown(text);
    expect(out).not.toContain('katex');
    expect(out).toContain(text);
  });

  it.each(['$x$', '$5x+3$', '$2 \\times 3$', '$n$-th'])('still sets a formula: %s', (text) => {
    expect(renderMarkdown(text)).toContain('katex');
  });

  it('renders inline and display math via KaTeX', () => {
    const inline = renderMarkdown('Euler: $e^{i\\pi}+1=0$');
    expect(inline).toContain('katex');

    const display = renderMarkdown('$$\\int_0^1 x^2\\,dx$$');
    expect(display).toContain('math-display');
    expect(display).toContain('katex');
  });
});

describe('renderDocument (the /view Markdown viewer)', () => {
  const html = (md: string, image?: (src: string) => string | null) => renderDocument(md, { image }).html;

  it('renders inline and display math with KaTeX', () => {
    const out = html('Inline $E=mc^2$ and\n\n$$\\int_0^1 x\\,dx$$');
    expect(out).toContain('class="katex"');
    expect(out).toContain('math-display');
  });

  it('gives headings unique, prefixed ids', () => {
    const out = html('# Setup\n\n## Setup\n\n## id');
    expect(out).toContain('id="md-setup"');
    expect(out).toContain('id="md-setup-1"');
    expect(out).toContain('id="md-id"');
  });

  it('removes scripts, handlers, forms, frames, styles and javascript: URLs', () => {
    const out = html([
      '<script>alert(1)</script>',
      '<img src="a.png" onerror="alert(1)">',
      '<a href="javascript:alert(1)">x</a>',
      '<form action="/x"><input name="q"><button formaction="/y">go</button></form>',
      '<iframe srcdoc="<script>alert(1)</script>"></iframe>',
      '<style>body{display:none}</style>',
      '<div style="background:url(https://evil.example/t.gif)">s</div>',
      '<svg><use href="https://evil.example/x.svg#a"></use></svg>',
      '<object data="x.swf"></object><embed src="x.swf">',
      '<meta http-equiv="refresh" content="0;url=https://evil.example">',
      '<base href="https://evil.example/">',
    ].join('\n'), (src) => `/resolved/${src}`);
    // Sanitized, not refused: the safe parts of the document are still there.
    expect(out).not.toContain('markdown-refused');
    expect(out).not.toMatch(/<script|onerror|javascript:|<form|<input|formaction|<iframe|srcdoc|<style|url\(|<object|<embed|<meta|<base/i);
    expect(out).not.toContain('evil.example/x.svg');
    expect(out).toContain('src="/resolved/a.png"');
  });

  it('routes every image src through the caller, and counts the ones it declines', () => {
    const result = renderDocument('![a](a.png) ![b](https://x.example/b.png) <img src="c.png" srcset="https://x.example/big.png 2x">', {
      image: (src) => (src.startsWith('http') ? null : `/files/${src}`),
    });
    expect(result.html).toContain('src="/files/a.png"');
    expect(result.html).toContain('src="/files/c.png"');
    expect(result.html).not.toContain('srcset');
    expect(result.html).not.toContain('src="https://x.example/b.png"');
    expect(result.html).toContain('md-image-blocked');
    expect(result.blockedImages).toBe(1);
  });

  it('loads no image at all without a resolver', () => {
    const result = renderDocument('![a](a.png)');
    expect(result.html).not.toMatch(/src=/);
    expect(result.blockedImages).toBe(1);
  });

  it('draws task boxes as pictures, not controls', () => {
    const out = html('- [x] done\n- [ ] todo');
    expect(out).not.toContain('<input');
    expect(out).toContain('task-box checked');
  });

  it('offers Copy but never Insert on code blocks', () => {
    const out = html('```sh\nrm -rf /\n```');
    expect(out).toContain('data-action="copy"');
    expect(out).not.toContain('data-action="insert"');
  });

  it('leaves the chat renderer unaffected by the document rules', () => {
    renderDocument('![a](a.png)');
    expect(renderMarkdown('![a](https://x.example/a.png)')).toContain('src="https://x.example/a.png"');
  });
});

describe('renderSurfaceMarkdown (a program\'s surface)', () => {
  it('shows raw HTML as text, never as markup', async () => {
    const { renderSurfaceMarkdown } = await import('./markdown');
    const html = renderSurfaceMarkdown('hi <b>bold</b> <img src=x onerror=alert(1)>\n\n<form><input></form>');
    expect(html).not.toContain('<b>');
    expect(html).not.toContain('<img');
    expect(html).not.toContain('<form');
    expect(html).toContain('&lt;b&gt;');
  });

  it('loads no image, even a markdown one', async () => {
    const { renderSurfaceMarkdown } = await import('./markdown');
    const html = renderSurfaceMarkdown('![x](https://example.com/a.png)');
    expect(html).not.toMatch(/\ssrc=/);
    expect(html).toContain('md-image-blocked');
  });

  it('renders ordinary markdown and offers Copy but never Insert', async () => {
    const { renderSurfaceMarkdown } = await import('./markdown');
    const html = renderSurfaceMarkdown('# Plan\n\n- [x] one\n\n```sh\nls\n```');
    expect(html).toContain('<h1>Plan</h1>');
    expect(html).toContain('data-action="copy"');
    expect(html).not.toContain('data-action="insert"');
  });

  it('puts each table in its own scroller, so a wide table never widens the text around it', async () => {
    const { renderSurfaceMarkdown } = await import('./markdown');
    const html = renderSurfaceMarkdown('Intro.\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\nMiddle.\n\n| c |\n|---|\n| 3 |\n');
    const doc = new DOMParser().parseFromString(`<div>${html}</div>`, 'text/html');
    const tables = [...doc.querySelectorAll('table')];
    expect(tables).toHaveLength(2);
    for (const t of tables) expect(t.parentElement?.classList.contains('md-table')).toBe(true);
    expect(doc.querySelectorAll('.md-table')).toHaveLength(2);
    expect(doc.querySelector('.md-table p')).toBeNull();
    expect(tables[0].querySelectorAll('thead th')).toHaveLength(2);
  });

  it('leaves a table written as raw HTML as text, unwrapped', async () => {
    const { renderSurfaceMarkdown } = await import('./markdown');
    const html = renderSurfaceMarkdown('<table><tr><td>x</td></tr></table>\n\n`<table>`');
    expect(html).not.toContain('md-table');
    expect(html).toContain('&lt;table&gt;');
  });
});

describe('renderMarkdown links', () => {
  const links = (markdown: string) => {
    const root = document.createElement('div');
    root.innerHTML = renderMarkdown(markdown);
    return [...root.querySelectorAll('a')].map((a) => a.dataset.path
      ? [a.textContent, a.dataset.path, a.dataset.line].filter(Boolean).join(' | ') : `${a.textContent} -> ${a.getAttribute('href')}`);
  };

  it('keeps a file destination through the sanitizer, Windows and line-suffixed ones too', () => {
    expect(links('[x](src/a.ts) [y](file.ts:12) [z](C:\\repo\\.claude\\x.md) [w](/srv/a.go#L3)'))
      .toEqual(['x | src/a.ts', 'y | file.ts | 12', 'z | C:\\repo\\.claude\\x.md', 'w | /srv/a.go | 3']);
  });

  it('links addresses and paths in text and inline code', () => {
    expect(links('https://example.com/a `http://localhost:5173` src/b.ts:4 `package.json`')).toEqual([
      'https://example.com/a -> https://example.com/a', 'http://localhost:5173 -> http://localhost:5173', 'src/b.ts:4 | src/b.ts | 4', 'package.json | package.json']);
  });

  it('leaves a fenced block unlinked, with its text and buttons whole', () => {
    const html = renderMarkdown('```sh\ncat src/a.ts https://example.com\n```');
    expect(html).not.toContain('<a');
    expect(html).toContain('cat src/a.ts https://example.com</code>');
    expect(html).toContain('data-action="insert"');
  });

  it('still drops a script destination and what a raw link carries', () => {
    const html = renderMarkdown('[a](javascript:alert(1)) <a href="src/a.ts" onclick="alert(2)">b</a>');
    expect(html).not.toMatch(/javascript:|onclick|alert\(2\)/);
    expect(html).toContain('data-path="src/a.ts"');
  });
});
