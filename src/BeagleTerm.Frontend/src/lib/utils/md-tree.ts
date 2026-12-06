/**
 * A file tree in markdown: a ```tree block, or the output of the `tree` command pasted as it is,
 * drawn as nested folders and files that collapse. Pure string work, no DOM and no dependencies,
 * so the notice renderer (markdown.ts) can call it while parsing; its output goes through the same
 * sanitizer as everything else in the body.
 *
 * Two shapes are read, and may be mixed:
 * - `tree` output: `├── name`, `└── name`, `│   ` (and `tree --charset ascii`'s `|-- ` / `` `-- ``),
 *   a root line above them and a "N directories, M files" line under them;
 * - indentation: one entry per line, children indented under their folder; a trailing `/` marks a
 *   folder that lists nothing.
 * A folder is an entry with children or a name ending in `/`. `name  # note` keeps the note.
 */

export interface TreeNode {
  name: string;
  note: string | null;
  dir: boolean;
  children: TreeNode[];
}

export interface ParsedTree {
  roots: TreeNode[];
  /** The `tree` command's closing count ("3 directories, 7 files"), when present. */
  caption: string | null;
  /** Entries past MAX_TREE_NODES that were not drawn. */
  omitted: number;
  count: number;
}

export const MAX_TREE_NODES = 2000;
/** Above this many entries, only the first level opens; the rest start collapsed. */
const OPEN_ALL_UP_TO = 200;

const CONNECTOR = /^([\s│|]*?)(?:[├└][─━-]{1,2}|[|`+\\]-{1,2})(?:\s|$)(.*)$/;
const SUMMARY = /^\d+\s+director(?:y|ies)(?:,\s*\d+\s+files?)?$/i;

/** True when a code block with no language is the `tree` command's output. */
export function looksLikeTreeOutput(text: string): boolean {
  const lines = text.split('\n').map((l) => l.trimEnd()).filter((l) => l.trim());
  if (lines.length < 2) return false;
  let connectors = 0;
  for (const [i, line] of lines.entries()) {
    if (CONNECTOR.test(line)) connectors++;
    else if (i !== 0 && !SUMMARY.test(line.trim())) return false;
  }
  return connectors >= 2;
}

export function parseTree(text: string): ParsedTree {
  const roots: TreeNode[] = [];
  const stack: Array<{ col: number; node: TreeNode }> = [];
  let caption: string | null = null;
  let count = 0;
  let omitted = 0;
  for (const raw of text.replace(/\t/g, '    ').split('\n')) {
    const line = raw.trimEnd();
    if (!line.trim()) continue;
    if (SUMMARY.test(line.trim())) {
      caption = line.trim();
      continue;
    }
    let col: number;
    let label: string;
    const m = CONNECTOR.exec(line);
    if (m) {
      // A connector at column c is a child of the line above it at column c (the tree root sits
      // at 0 with its children's connectors also at 0), so it ranks one past its column.
      col = m[1].length + 1;
      label = m[2];
    } else {
      col = line.length - line.trimStart().length;
      label = line.trim();
    }
    if (!label) continue;
    if (count >= MAX_TREE_NODES) {
      omitted++;
      continue;
    }
    count++;
    const noteAt = label.search(/\s+#\s/);
    const note = noteAt > 0 ? label.slice(noteAt).replace(/^\s+#\s/, '').trim() : null;
    let name = noteAt > 0 ? label.slice(0, noteAt).trim() : label;
    const slash = name.length > 1 && name.endsWith('/');
    if (slash) name = name.slice(0, -1);
    const node: TreeNode = { name, note, dir: slash, children: [] };
    while (stack.length && stack[stack.length - 1].col >= col) stack.pop();
    const parent = stack[stack.length - 1];
    if (parent) {
      parent.node.children.push(node);
      parent.node.dir = true;
    } else {
      roots.push(node);
    }
    stack.push({ col, node });
  }
  return { roots, caption, omitted, count };
}

const FOLDER_ICON = '<svg class="md-tree-icon" viewBox="0 0 16 16" aria-hidden="true"><path d="M1.5 3.5h4.3l1.4 1.5h7.3v8.5h-13z"/></svg>';
const FILE_ICON = '<svg class="md-tree-icon" viewBox="0 0 16 16" aria-hidden="true"><path d="M3.5 1.5h6l3 3v10h-9z"/></svg>';

function escape(text: string): string {
  return text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
}

function label(node: TreeNode): string {
  const note = node.note ? ` <span class="md-tree-note">${escape(node.note)}</span>` : '';
  return `<span class="md-tree-name">${escape(node.name)}</span>${note}`;
}

function renderNodes(nodes: TreeNode[], depth: number, openAll: boolean): string {
  const items = nodes.map((node) => {
    if (!node.dir) return `<li class="md-tree-file">${FILE_ICON}${label(node)}</li>`;
    if (!node.children.length) return `<li class="md-tree-dir md-tree-empty">${FOLDER_ICON}${label(node)}</li>`;
    const open = openAll || depth === 0 ? ' open' : '';
    return `<li class="md-tree-dir"><details${open}><summary>${FOLDER_ICON}${label(node)}</summary>${renderNodes(node.children, depth + 1, openAll)}</details></li>`;
  });
  return `<ul>${items.join('')}</ul>`;
}

/** The tree as HTML (still to be sanitized with the rest of the body). */
export function renderTree(text: string): string {
  const tree = parseTree(text);
  if (!tree.roots.length) return `<pre><code>${escape(text)}</code></pre>`;
  const caption = [tree.caption, tree.omitted ? `${tree.omitted} more entries not shown` : null]
    .filter(Boolean)
    .map((c) => `<div class="md-tree-caption">${escape(c!)}</div>`)
    .join('');
  return `<div class="md-tree">${renderNodes(tree.roots, 0, tree.count <= OPEN_ALL_UP_TO)}${caption}</div>`;
}

/**
 * Fences `tree` output pasted into a body without a fence, so it is drawn as a tree instead of being
 * run together into one paragraph. Only outside fences; a run needs two connector lines, and takes
 * the root line just above it and the count line just under it.
 */
export function fenceBareTrees(markdown: string): string {
  const lines = markdown.split('\n');
  const out: string[] = [];
  let fence: string | null = null;
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    const opener = /^\s{0,3}(`{3,}|~{3,})/.exec(line);
    if (fence) {
      out.push(line);
      if (opener && opener[1][0] === fence[0] && opener[1].length >= fence.length && !line.trim().slice(opener[1].length).trim()) fence = null;
      continue;
    }
    if (opener) {
      fence = opener[1];
      out.push(line);
      continue;
    }
    if (!CONNECTOR.test(line) || /^\s{4}/.test(line) && !/[├└│]/.test(line)) {
      out.push(line);
      continue;
    }
    let end = i;
    while (end < lines.length && CONNECTOR.test(lines[end])) end++;
    if (end - i < 2) {
      out.push(line);
      continue;
    }
    const run = lines.slice(i, end);
    // The root line ("." or "src/") sits directly above, alone on its line.
    const prev = out[out.length - 1];
    if (prev !== undefined && prev.trim() && !/\s/.test(prev.trim()) && (out.length < 2 || !out[out.length - 2].trim())) {
      run.unshift(out.pop()!);
    }
    if (end < lines.length && SUMMARY.test(lines[end].trim())) run.push(lines[end++]);
    else if (end + 1 < lines.length && !lines[end].trim() && SUMMARY.test(lines[end + 1].trim())) {
      run.push(lines[end + 1]);
      end += 2;
    }
    out.push('```tree', ...run, '```');
    i = end - 1;
  }
  return out.join('\n');
}
