// @vitest-environment happy-dom
import { describe, expect, it } from 'vitest';
import { classifyPath, fileLinkTarget, findLinks, findPaths, linkedText, linkifyOutput, pathLinkFromEvent, resolveAgentPath } from './agent-path-links';

const paths = (text: string, inCode = false) => findPaths(text, inCode).map((m) => m.path);

describe('findPaths', () => {
  it('finds absolute POSIX, Windows and home paths', () => {
    expect(paths('see /etc/hosts and C:\\Users\\me\\x.txt or C:/a/b and ~/notes.md'))
      .toEqual(['/etc/hosts', 'C:\\Users\\me\\x.txt', 'C:/a/b', '~/notes.md']);
  });

  it('takes a one-segment absolute path only with an extension', () => {
    expect(paths('/claude starts a chat; /init.sh runs')).toEqual(['/init.sh']);
  });

  it('finds relative paths with a slash and an extension, or a ./ prefix', () => {
    expect(paths('edited src/lib/foo.ts and ./run and ../lib/x')).toEqual(['src/lib/foo.ts', './run', '../lib/x']);
  });

  it('splits off :line:col and (line,col)', () => {
    const [a, b, c] = findPaths('at src/a.ts:12:5, b.cs(3,4) and foo.ts:9.');
    expect(a).toMatchObject({ path: 'src/a.ts', line: 12, column: 5 });
    expect(b).toMatchObject({ path: 'b.cs', line: 3, column: 4 });
    expect(c).toMatchObject({ path: 'foo.ts', line: 9 });
    expect(c.column).toBeUndefined();
  });

  it('covers the line suffix in the link span but not trailing punctuation', () => {
    const text = 'see (src/a.ts:12).';
    const [m] = findPaths(text);
    expect(text.slice(m.start, m.end)).toBe('src/a.ts:12');
  });

  it('takes a bare file name only in code or with a line', () => {
    expect(paths('edit package.json now')).toEqual([]);
    expect(paths('package.json', true)).toEqual(['package.json']);
    expect(paths('Node.js and Vue.js are fine')).toEqual([]);
  });

  it('leaves URLs, versions, dates, ratios and prose alone', () => {
    expect(paths('https://example.com/a/b.html www.example.com/x.js v1.2.3 1.2.3 2026/11/25 and/or km/h TCP/IP //share/x')).toEqual([]);
    expect(paths('e.g. i.e. 3.14 50/50')).toEqual([]);
  });

  it('strips surrounding quotes and brackets', () => {
    expect(paths('"src/a.ts" [lib/b.svelte] `./c`')).toEqual(['src/a.ts', 'lib/b.svelte', './c']);
  });
});

describe('classifyPath', () => {
  it('refuses a bare name outside code', () => {
    expect(classifyPath('README.md', false)).toBe(false);
    expect(classifyPath('README.md', true)).toBe(true);
  });
  it('accepts a directory with a trailing slash', () => {
    expect(classifyPath('/home/me/', false)).toBe(true);
  });
});

describe('resolveAgentPath', () => {
  it('keeps absolute paths', () => {
    expect(resolveAgentPath('/etc/hosts', '/home/me')).toBe('/etc/hosts');
    expect(resolveAgentPath('~/x', '/home/me')).toBe('~/x');
    expect(resolveAgentPath('D:\\x', 'C:\\work')).toBe('D:\\x');
  });
  it('joins relative paths to the agent cwd in the host separator', () => {
    expect(resolveAgentPath('src/a.ts', '/home/me/repo/')).toBe('/home/me/repo/src/a.ts');
    expect(resolveAgentPath('./a/../b.ts', '/r')).toBe('/r/b.ts');
    expect(resolveAgentPath('src/a.ts', 'C:\\work\\repo')).toBe('C:\\work\\repo\\src\\a.ts');
    expect(resolveAgentPath('../../../x', '/a')).toBe('/x');
  });
  it('leaves a relative path to the host without a cwd', () => {
    expect(resolveAgentPath('src/a.ts', null)).toBe('src/a.ts');
  });
});

describe('linkifyOutput', () => {
  function render(html: string): HTMLElement {
    const root = document.createElement('div');
    root.innerHTML = html;
    return root;
  }

  it('links paths in text and inline code, not in code blocks or links', () => {
    const root = render(
      '<p>Changed src/a.ts:3 and <code>package.json</code>.</p>' +
      '<div class="code-block"><pre><code>src/b.ts</code></pre></div>' +
      '<a href="https://x">src/c.ts</a>'
    );
    linkifyOutput(root);
    const links = [...root.querySelectorAll('a.path-link')] as HTMLElement[];
    expect(links.map((a) => a.dataset.path)).toEqual(['src/a.ts', 'package.json']);
    expect(links[0].dataset.line).toBe('3');
    expect(links[0].textContent).toBe('src/a.ts:3');
    expect(root.querySelector('p')!.textContent).toBe('Changed src/a.ts:3 and package.json.');
  });

  it('is idempotent', () => {
    const root = render('<p>see /etc/hosts</p>');
    linkifyOutput(root);
    linkifyOutput(root);
    expect(root.querySelectorAll('a.path-link')).toHaveLength(1);
  });

  it('reads the link back from a click', () => {
    const root = render('<p>at lib/x.ts:7:2</p>');
    linkifyOutput(root);
    const a = root.querySelector('a.path-link')!;
    const event = new MouseEvent('click', { bubbles: true });
    Object.defineProperty(event, 'target', { value: a });
    expect(pathLinkFromEvent(event)).toEqual({ path: 'lib/x.ts', line: 7, column: 2, el: a });
  });

  it('links web addresses in inline code, and a path inside an address is part of it', () => {
    const root = render('<p>at <code>http://localhost:5173/src/a.ts</code> and (https://example.com/x).</p>');
    linkifyOutput(root);
    expect([...root.querySelectorAll('a')].map((a) => a.getAttribute('href'))).toEqual(['http://localhost:5173/src/a.ts', 'https://example.com/x']);
    expect(root.querySelector('.path-link')).toBeNull();
  });

  it('turns a link whose destination is a file into a path link, and leaves other links', () => {
    const root = render('<a href="src/a.ts:4">x</a><a href="https://example.com/a.ts">y</a><a href="#part">z</a>');
    linkifyOutput(root);
    const [file, web, part] = root.querySelectorAll('a');
    expect(file.dataset).toMatchObject({ path: 'src/a.ts', line: '4' });
    expect(file.getAttribute('href')).toBe('#');
    expect(web.className + part.className).toBe('');
  });
});

describe('linkedText', () => {
  it('shows a recorded screen with its links, in the folder it was printed in', () => {
    const pre = document.createElement('pre');
    pre.dataset.cwd = '/work/app';
    const screen = '  Local: http://localhost:5173/\n<b>src/a.ts:3</b> failed';
    linkedText(screen)(pre);
    linkedText(screen)(pre); // the screen changed: replaced, not appended
    expect(pre.textContent).toBe(screen);
    expect(pre.querySelector('b')).toBeNull();
    expect(pre.querySelector('a')!.getAttribute('href')).toBe('http://localhost:5173/');
  });

  it('gives a click the folder', () => {
    const pre = document.createElement('pre');
    pre.dataset.cwd = '/work/app';
    linkedText('at src/a.ts:3')(pre);
    const event = new MouseEvent('click');
    Object.defineProperty(event, 'target', { value: pre.querySelector('a') });
    expect(pathLinkFromEvent(event)).toMatchObject({ path: 'src/a.ts', line: 3, cwd: '/work/app' });
  });
});

describe('fileLinkTarget', () => {
  it.each([
    ['src/a.ts', { path: 'src/a.ts' }],
    ['README.md#usage', { path: 'README.md' }],
    ['/etc/hosts', { path: '/etc/hosts' }],
    ['file.ts:12', { path: 'file.ts', line: 12 }],
    ['src/a.ts:12:5', { path: 'src/a.ts', line: 12, column: 5 }],
    ['src/a.ts:12-20', { path: 'src/a.ts', line: 12 }],
    ['src/a.ts#L12-L20', { path: 'src/a.ts', line: 12 }],
    ['C:%5CUsers%5Cme%5Cx.txt:3', { path: 'C:\\Users\\me\\x.txt', line: 3 }],
    ['C:/a/b.ts', { path: 'C:/a/b.ts' }],
    ['file:///home/me/a%20b.md', { path: '/home/me/a b.md' }],
    ['file:///C:/a/b.md', { path: 'C:/a/b.md' }],
  ])('%s is a file', (href, target) => expect(fileLinkTarget(href)).toEqual(target));

  it.each(['https://example.com/a.ts', 'mailto:me@example.com', 'tel:5551234', '//example.com/a.ts', 'www.example.com/a',
    'localhost:3000', '127.0.0.1:80/x', '#part', '', 'javascript:alert(1)', 'vscode://file/a.ts:3'])(
    '%s is not', (href) => expect(fileLinkTarget(href)).toBeNull());
});

describe('findLinks', () => {
  it('gives addresses and paths in the order they stand', () => {
    expect(findLinks('src/a.ts then https://example.com/b.ts then /etc/hosts').map((l) => l.url ?? l.path.path))
      .toEqual(['src/a.ts', 'https://example.com/b.ts', '/etc/hosts']);
  });
  it('takes a range of lines as its first', () => {
    expect(findLinks('src/a.ts:12-20')[0]).toMatchObject({ start: 0, end: 14, path: { path: 'src/a.ts', line: 12 } });
  });
});

describe('Claude Code status lines', () => {
  // Pasted from a real recap: each names exactly one file, written relative to where the agent works.
  const lines: Array<[string, string]> = [
    ['Referenced file docs/design/spec-hub-features.md', 'docs/design/spec-hub-features.md'],
    ['Read ../../../../../tmp/claude-1000/-home-beagle-work-core-track/bea7b6d7/scratchpad/spec-prod-issues.md (51 lines)',
      '../../../../../tmp/claude-1000/-home-beagle-work-core-track/bea7b6d7/scratchpad/spec-prod-issues.md'],
    ['Read v2/tests/Worktrack.Tests/Engine/Agents/ProviderRefusalTests.cs (92 lines)', 'v2/tests/Worktrack.Tests/Engine/Agents/ProviderRefusalTests.cs'],
    ['Read .claude/rules/test-containers-belong-to-a-tman-run.md (28 lines)', '.claude/rules/test-containers-belong-to-a-tman-run.md'],
  ];
  it.each(lines)('%s', (line, path) => {
    const found = findPaths(line);
    expect(found.map((m) => m.path)).toEqual([path]);
    expect(line.slice(found[0].start, found[0].end)).toBe(path);
  });

  it('a skills line names no file', () => {
    expect(findPaths('Skills restored (artifact-design, worktrack-testing)')).toEqual([]);
  });
});
