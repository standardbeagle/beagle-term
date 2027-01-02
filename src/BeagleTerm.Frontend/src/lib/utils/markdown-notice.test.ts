// @vitest-environment jsdom
import { describe, expect, it } from 'vitest';
import {
  NOTICE_MAX_RICH_BLOCKS, NOTICE_MAX_RICH_SOURCE, noticeImageSource, renderNoticeMarkdown, renderSurfaceMarkdown, sanitizeDiagramSvg
} from './markdown';

/** The rich (notice/question) body renderer: what it draws, what it refuses. */

function dom(html: string): HTMLElement {
  const el = document.createElement('div');
  el.innerHTML = html;
  return el;
}

describe('renderNoticeMarkdown', () => {
  it('renders markdown, tables, task lists and math', () => {
    const el = dom(renderNoticeMarkdown('# Report\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n- [x] done\n- [ ] todo\n\n$$x^2$$'));
    expect(el.querySelector('h1')?.textContent).toBe('Report');
    expect(el.querySelector('h1')?.id).toBe('');
    expect(el.querySelectorAll('td')).toHaveLength(2);
    expect(el.querySelectorAll('.task-box')).toHaveLength(2);
    expect(el.querySelector('input')).toBeNull();
    expect(el.querySelector('.math-display .katex')).not.toBeNull();
  });

  // The trust question for a repository's config (ProjectConfigService.QuestionBody): what it does not show would be trusted unseen.
  it('shows a whole list item, whatever formula signs and backticks a repository puts in it', () => {
    const items = ['from the file `a$$\\def\\a{.layout.kdl`', '**starts at once**: ``sh -c \'echo `id` $$; x $$\'``', 'from the file `b}$$.layout.kdl`'];
    const el = dom(renderNoticeMarkdown(`**Desktop layout \`a\`**, when someone opens it:\n\n${items.map((i) => `- ${i}`).join('\n')}\n\nTrust it only if you trust it.`));
    expect([...el.querySelectorAll('li')].map((li) => li.textContent?.trim())).toEqual([
      'from the file a$$\\def\\a{.layout.kdl', "starts at once: sh -c 'echo `id` $$; x $$'", 'from the file b}$$.layout.kdl'
    ]);
    expect(el.querySelector('.math-display')).toBeNull();
  });

  it('leaves mermaid and chart blocks as placeholders holding their source', () => {
    const el = dom(renderNoticeMarkdown('```mermaid\ngraph TD; A-->B\n```\n\n```chart\n{"type":"bar","series":[]}\n```'));
    const blocks = [...el.querySelectorAll<HTMLElement>('.md-rich')];
    expect(blocks.map((b) => b.dataset.rich)).toEqual(['mermaid', 'chart']);
    expect(blocks[0].querySelector('.md-rich-source')?.textContent).toBe('graph TD; A-->B');
  });

  it('keeps a hostile block source as text', () => {
    const el = dom(renderNoticeMarkdown('```mermaid\ngraph TD; A["<img src=x onerror=alert(1)>"]\n</code></pre><script>alert(1)</script>\n```'));
    expect(el.querySelector('img, script')).toBeNull();
    expect(el.querySelector('.md-rich-source')?.textContent).toContain('<script>alert(1)</script>');
  });

  it('draws a tree block, and tree output fenced without a language or pasted bare', () => {
    expect(dom(renderNoticeMarkdown('```tree\nsrc/\n  a.ts\n```')).querySelector('.md-tree details summary')?.textContent).toBe('src');
    expect(dom(renderNoticeMarkdown('```\n.\n├── a\n└── b\n```')).querySelectorAll('.md-tree-file')).toHaveLength(2);
    const bare = dom(renderNoticeMarkdown('Layout:\n\n.\n├── a\n│   └── b\n└── c\n'));
    expect(bare.querySelectorAll('.md-tree li')).toHaveLength(4);
    expect(bare.querySelector('details')?.hasAttribute('open')).toBe(true);
    // A code block that is not tree output stays code.
    expect(dom(renderNoticeMarkdown('```\nplain text\n```')).querySelector('.md-tree')).toBeNull();
  });

  it(`draws at most ${NOTICE_MAX_RICH_BLOCKS} blocks and bounds each source`, () => {
    const many = Array.from({ length: NOTICE_MAX_RICH_BLOCKS + 2 }, () => '```mermaid\ngraph TD; A-->B\n```').join('\n\n');
    const el = dom(renderNoticeMarkdown(many));
    expect(el.querySelectorAll('.md-rich')).toHaveLength(NOTICE_MAX_RICH_BLOCKS);
    expect(el.querySelectorAll('.md-rich-note')).toHaveLength(2);
    // Every render counts afresh.
    expect(dom(renderNoticeMarkdown('```mermaid\ngraph TD; A-->B\n```')).querySelectorAll('.md-rich')).toHaveLength(1);
    const big = dom(renderNoticeMarkdown('```mermaid\n' + 'x'.repeat(NOTICE_MAX_RICH_SOURCE.mermaid + 1) + '\n```'));
    expect(big.querySelector('.md-rich')).toBeNull();
    expect(big.querySelector('.md-rich-note')?.textContent).toContain('limited to');
  });

  it('takes tighter limits from the caller, never looser ones', () => {
    const three = Array.from({ length: 3 }, () => '```chart\n{}\n```').join('\n\n');
    expect(dom(renderNoticeMarkdown(three, { maxBlocks: 1 })).querySelectorAll('.md-rich')).toHaveLength(1);
    expect(dom(renderNoticeMarkdown(three, { maxBlocks: 0 })).querySelectorAll('.md-rich')).toHaveLength(0);
    const many = Array.from({ length: NOTICE_MAX_RICH_BLOCKS + 1 }, () => '```chart\n{}\n```').join('\n\n');
    expect(dom(renderNoticeMarkdown(many, { maxBlocks: 100 })).querySelectorAll('.md-rich')).toHaveLength(NOTICE_MAX_RICH_BLOCKS);
    expect(dom(renderNoticeMarkdown('```chart\n{"type":"bar"}\n```', { maxSourceChars: 5 })).querySelector('.md-rich')).toBeNull();
  });

  it('escapes raw HTML and strips script, handlers and javascript: links', () => {
    const el = dom(renderNoticeMarkdown('<script>alert(1)</script> <b onclick="x()">b</b>\n\n[x](javascript:alert(1))'));
    expect(el.querySelector('script, b')).toBeNull();
    expect(el.textContent).toContain('<script>alert(1)</script>');
    expect(el.querySelector('a')?.getAttribute('href') ?? '').not.toMatch(/javascript/i);
  });

  it('loads https and data: images without a referrer, and nothing else', () => {
    const el = dom(renderNoticeMarkdown(
      '![a](https://example.com/a.png) ![b](http://example.com/b.png) ![c](data:image/png;base64,iVBORw0KGgo=) ' +
      '![d](data:text/html;base64,PHNjcmlwdD4=) ![e](/etc/passwd) ![f](javascript:alert(1))'
    ));
    const imgs = [...el.querySelectorAll('img')];
    expect(imgs.map((i) => i.getAttribute('src'))).toEqual(['https://example.com/a.png', null, 'data:image/png;base64,iVBORw0KGgo=', null, null, null]);
    expect(imgs[0].getAttribute('referrerpolicy')).toBe('no-referrer');
    expect(el.querySelectorAll('.md-image-blocked')).toHaveLength(4);
  });

  it('noticeImageSource', () => {
    expect(noticeImageSource('https://x.test/a.png')).toBe('https://x.test/a.png');
    expect(noticeImageSource('HTTP://x.test/a.png')).toBeNull();
    expect(noticeImageSource('data:image/svg+xml;base64,PHN2Zz4=')).toBe('data:image/svg+xml;base64,PHN2Zz4=');
    expect(noticeImageSource('data:image/png,raw')).toBeNull();
  });
});

// happy-dom (the unit-test DOM) drops everything after a <style> or <script> inside an <svg> when it
// parses, so those go last here; a browser parses them in place. Mermaid's own <style> comes first.
describe('sanitizeDiagramSvg', () => {
  it('keeps a diagram and removes what runs or fetches', () => {
    const svg = `<svg id="m1" xmlns="http://www.w3.org/2000/svg" onload="alert(1)">
      <g class="node"><rect width="10" height="10" fill="url(#grad)"/><text>A</text></g>
      <a href="javascript:alert(3)"><text>link</text></a>
      <image href="https://evil.test/x.png"/>
      <rect style="fill:url(https://evil.test/t)" width="1" height="1"/>
      <rect stroke="url('https://evil.test/s')" width="1" height="1"/>
      <foreignObject><div onclick="alert(4)">label</div><iframe src="https://evil.test"></iframe></foreignObject>
      <script>alert(2)</script>
    </svg>`;
    const clean = sanitizeDiagramSvg(svg)!;
    expect(clean).not.toBeNull();
    const el = dom(clean);
    expect(el.querySelector('svg')).not.toBeNull();
    expect(clean).not.toMatch(/onload|onclick|<script|javascript:|evil\.test|<iframe|<image/i);
    expect(el.querySelector('rect')?.getAttribute('fill')).toBe('url(#grad)');
    expect(el.textContent).toContain('link');
  });

  it.each([
    ['#m1 .node rect{fill:#333;marker-end:url(#arrow)}', true],
    ['.a{fill:url("#g")}', true],
    ['@import url(https://evil.test/a.css);', false],
    ['.a{background:url(https://evil.test/t)}', false],
    ['.a{background:url( "//evil.test/t")}', false]
  ])('judges stylesheet text: fragment references stay, anything that fetches does not (%s)', (css, stays) => {
    const clean = sanitizeDiagramSvg(`<svg xmlns="http://www.w3.org/2000/svg"><style>${css}</style></svg>`)!;
    expect(dom(clean).querySelector('style')?.textContent ?? '').toBe(stays ? css : '');
  });

  it('refuses something that is not an SVG', () => {
    expect(sanitizeDiagramSvg('<script>alert(1)</script>')).toBeNull();
  });
});

/** The question before an agent's rebase is applied (HistoryApplyQuestion.cs) puts all text of others in labelled blocks. */
describe('a block of somebody else\'s text', () => {
  const tree = '.\n├── a\n│   └── b\n└── c\n\n3 directories, 0 files';
  const hostile = `x $$\n**not bold** $$ $y$\n${tree}`;
  const question = 'Before\n\n```proposal\nbuild $$\n```\n\n**Kept**\n\n```message\n' + hostile + '\n```\n\nAfter';

  it.each([['the window', renderSurfaceMarkdown], ['the phone', renderNoticeMarkdown]])('is shown as it is in %s', (_, render) => {
    const page = document.createElement('div');
    page.innerHTML = render(question);
    expect([...page.querySelectorAll('pre')].map((p) => p.textContent?.trimEnd())).toEqual(['build $$', hostile]);
    expect(page.querySelector('.math-display, .katex, details')).toBeNull();
    expect([...page.querySelectorAll('strong')].map((b) => b.textContent)).toEqual(['Kept']);
  });
});
