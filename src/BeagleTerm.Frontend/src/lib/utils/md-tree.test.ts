import { describe, it, expect } from 'vitest';
import { fenceBareTrees, looksLikeTreeOutput, MAX_TREE_NODES, parseTree, renderTree } from './md-tree';

const TREE_OUTPUT = `.
├── src
│   ├── main.ts
│   └── lib
│       └── util.ts  # the helpers
├── docs/
└── README.md

3 directories, 3 files`;

describe('parseTree', () => {
  it('reads tree command output: nesting, folders, notes and the count line', () => {
    const t = parseTree(TREE_OUTPUT);
    expect(t.caption).toBe('3 directories, 3 files');
    expect(t.roots).toHaveLength(1);
    const root = t.roots[0];
    expect(root.name).toBe('.');
    expect(root.children.map((c) => [c.name, c.dir])).toEqual([['src', true], ['docs', true], ['README.md', false]]);
    const lib = root.children[0].children[1];
    expect(lib.dir).toBe(true);
    expect(lib.children[0]).toMatchObject({ name: 'util.ts', note: 'the helpers', dir: false });
  });

  it('reads tree --charset ascii output', () => {
    const t = parseTree('app\n|-- a\n|   `-- b.txt\n`-- c.txt');
    expect(t.roots[0].children.map((c) => c.name)).toEqual(['a', 'c.txt']);
    expect(t.roots[0].children[0].children[0].name).toBe('b.txt');
  });

  it('reads an indented list, with a trailing slash for an empty folder', () => {
    const t = parseTree('src/\n  app.ts\n  views/\n    home.svelte\nbuild/\npackage.json');
    expect(t.roots.map((r) => [r.name, r.dir])).toEqual([['src', true], ['build', true], ['package.json', false]]);
    expect(t.roots[0].children[1].children[0].name).toBe('home.svelte');
  });

  it(`stops at ${MAX_TREE_NODES} entries and counts the rest`, () => {
    const t = parseTree(Array.from({ length: MAX_TREE_NODES + 5 }, (_, i) => `f${i}`).join('\n'));
    expect(t.count).toBe(MAX_TREE_NODES);
    expect(t.omitted).toBe(5);
    expect(renderTree(Array.from({ length: MAX_TREE_NODES + 5 }, (_, i) => `f${i}`).join('\n'))).toContain('5 more entries not shown');
  });
});

describe('renderTree', () => {
  it('draws folders as collapsible details with icons, and escapes names', () => {
    const html = renderTree('.\n├── <img src=x onerror=alert(1)>\n│   └── a.ts\n└── b.ts');
    expect(html).toContain('<details open><summary>');
    expect(html).toContain('class="md-tree-icon"');
    expect(html).toContain('&lt;img src=x onerror=alert(1)&gt;');
    expect(html).not.toContain('<img');
  });

  it('starts deep levels collapsed in a big tree', () => {
    const lines = ['root', ...Array.from({ length: 300 }, (_, i) => `  d${i}/\n    f${i}`)];
    const html = renderTree(lines.join('\n'));
    expect(html.match(/<details open>/g)).toHaveLength(1);
    expect(html).toContain('<details><summary>');
  });
});

describe('looksLikeTreeOutput', () => {
  it('recognises tree output and nothing else', () => {
    expect(looksLikeTreeOutput(TREE_OUTPUT)).toBe(true);
    expect(looksLikeTreeOutput('ls -la\ntotal 4')).toBe(false);
    expect(looksLikeTreeOutput('| a | b |\n|---|---|\n| 1 | 2 |')).toBe(false);
    expect(looksLikeTreeOutput('└── only one')).toBe(false);
  });
});

describe('fenceBareTrees', () => {
  it('fences bare tree output with its root and count lines', () => {
    const out = fenceBareTrees(`Layout:\n\n${TREE_OUTPUT}\n\nDone.`);
    expect(out).toBe(`Layout:\n\n\`\`\`tree\n${TREE_OUTPUT.replace('\n\n3 dir', '\n3 dir')}\n\`\`\`\n\nDone.`);
  });

  it('leaves fenced blocks and tables alone', () => {
    const fenced = '```\n├── a\n└── b\n```';
    expect(fenceBareTrees(fenced)).toBe(fenced);
    const table = '| a | b |\n|---|---|\n| 1 | 2 |';
    expect(fenceBareTrees(table)).toBe(table);
  });
});
