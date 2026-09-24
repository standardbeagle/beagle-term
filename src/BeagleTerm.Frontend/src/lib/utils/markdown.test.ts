// @vitest-environment happy-dom
import { describe, expect, it } from 'vitest';
import { renderMarkdown, decodeCode } from './markdown';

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

  it('keeps a code block with a working copy/insert toolbar', () => {
    const html = renderMarkdown('```js\nconst x = 1;\n```');
    expect(html).toContain('class="code-block"');
    expect(html).toContain('data-action="copy"');
    expect(html).toContain('data-action="insert"');

    const match = html.match(/data-code="([^"]+)"/);
    expect(match).not.toBeNull();
    expect(decodeCode(match![1])).toBe('const x = 1;');
  });

  it('renders inline and display math via KaTeX', () => {
    const inline = renderMarkdown('Euler: $e^{i\\pi}+1=0$');
    expect(inline).toContain('katex');

    const display = renderMarkdown('$$\\int_0^1 x^2\\,dx$$');
    expect(display).toContain('math-display');
    expect(display).toContain('katex');
  });
});
