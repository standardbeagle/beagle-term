// @vitest-environment happy-dom
import { describe, expect, it } from 'vitest';
import { classifyPath, findPaths, linkifyPaths, pathLinkFromEvent, resolveAgentPath } from './agent-path-links';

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

describe('linkifyPaths', () => {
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
    expect(linkifyPaths(root)).toBe(2);
    const links = [...root.querySelectorAll('a.path-link')] as HTMLElement[];
    expect(links.map((a) => a.dataset.path)).toEqual(['src/a.ts', 'package.json']);
    expect(links[0].dataset.line).toBe('3');
    expect(links[0].textContent).toBe('src/a.ts:3');
    expect(root.querySelector('p')!.textContent).toBe('Changed src/a.ts:3 and package.json.');
  });

  it('is idempotent', () => {
    const root = render('<p>see /etc/hosts</p>');
    linkifyPaths(root);
    expect(linkifyPaths(root)).toBe(0);
    expect(root.querySelectorAll('a.path-link')).toHaveLength(1);
  });

  it('reads the link back from a click', () => {
    const root = render('<p>at lib/x.ts:7:2</p>');
    linkifyPaths(root);
    const a = root.querySelector('a.path-link')!;
    const event = new MouseEvent('click', { bubbles: true });
    Object.defineProperty(event, 'target', { value: a });
    expect(pathLinkFromEvent(event)).toEqual({ path: 'lib/x.ts', line: 7, column: 2 });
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
