import { parse as parseYaml } from 'yaml';
import type { DataFormat } from './tree-format';
import { formatBytes } from '$lib/utils/format-bytes';

// Startup code (viewer routing) imports detectFormat from tree-format directly; this module is
// only reached through the lazily loaded TreeViewer, so `yaml` stays out of the main chunk.
export { detectFormat, type DataFormat } from './tree-format';

export interface TreeNodeData {
  key: string;
  type: 'string' | 'number' | 'boolean' | 'null' | 'object' | 'array';
  value: unknown;
  childCount: number;
  children?: TreeNodeData[];
}

export function parseContent(content: string, format: DataFormat): unknown {
  switch (format) {
    case 'json':
      return JSON.parse(content);
    case 'yaml':
      return parseYaml(content);
    case 'xml':
      return parseXmlString(content);
  }
}

function parseXmlString(content: string): Record<string, unknown> {
  const parser = new DOMParser();
  const doc = parser.parseFromString(content, 'application/xml');
  const parseError = doc.querySelector('parsererror');
  if (parseError) {
    throw new Error(`XML parse error: ${parseError.textContent}`);
  }
  return xmlNodeToObject(doc.documentElement);
}

function xmlNodeToObject(
  node: Element,
): Record<string, unknown> {
  const result: Record<string, unknown> = {};

  if (node.attributes.length > 0) {
    const attrs: Record<string, string> = {};
    for (let i = 0; i < node.attributes.length; i++) {
      const attr = node.attributes[i];
      attrs[`@${attr.name}`] = attr.value;
    }
    result['@attributes'] = attrs;
  }

  const childElements = Array.from(node.children);
  if (childElements.length === 0) {
    const text = node.textContent?.trim() ?? '';
    if (Object.keys(result).length === 0) {
      return { '#text': text } as Record<string, unknown>;
    }
    if (text) {
      result['#text'] = text;
    }
    return result;
  }

  const grouped: Record<string, Element[]> = {};
  for (const child of childElements) {
    const tag = child.tagName;
    if (!grouped[tag]) grouped[tag] = [];
    grouped[tag].push(child);
  }

  for (const [tag, elements] of Object.entries(grouped)) {
    if (elements.length === 1) {
      result[tag] = xmlNodeToObject(elements[0]);
    } else {
      result[tag] = elements.map((el) => xmlNodeToObject(el));
    }
  }

  return result;
}

export function buildTree(data: unknown, rootKey: string = 'root'): TreeNodeData {
  return valueToNode(rootKey, data);
}

function valueToNode(key: string, value: unknown): TreeNodeData {
  if (value === null || value === undefined) {
    return { key, type: 'null', value: null, childCount: 0 };
  }

  if (Array.isArray(value)) {
    const children = value.map((item, index) => valueToNode(String(index), item));
    return {
      key,
      type: 'array',
      value,
      childCount: value.length,
      children,
    };
  }

  if (typeof value === 'object') {
    const entries = Object.entries(value as Record<string, unknown>);
    const children = entries.map(([k, v]) => valueToNode(k, v));
    return {
      key,
      type: 'object',
      value,
      childCount: entries.length,
      children,
    };
  }

  if (typeof value === 'string') {
    return { key, type: 'string', value, childCount: 0 };
  }

  if (typeof value === 'number') {
    return { key, type: 'number', value, childCount: 0 };
  }

  if (typeof value === 'boolean') {
    return { key, type: 'boolean', value, childCount: 0 };
  }

  return { key, type: 'string', value: String(value), childCount: 0 };
}

export function buildJsonPath(parentPath: string, key: string, parentType: 'object' | 'array'): string {
  if (parentType === 'array') {
    return `${parentPath}[${key}]`;
  }
  return parentPath ? `${parentPath}.${key}` : key;
}

export function filterTree(node: TreeNodeData, term: string): boolean {
  const lowerTerm = term.toLowerCase();

  const keyMatch = node.key.toLowerCase().includes(lowerTerm);
  const valueMatch =
    node.type !== 'object' &&
    node.type !== 'array' &&
    String(node.value).toLowerCase().includes(lowerTerm);

  if (keyMatch || valueMatch) return true;

  if (node.children) {
    return node.children.some((child) => filterTree(child, term));
  }

  return false;
}

export function countNodes(node: TreeNodeData): number {
  let count = 1;
  if (node.children) {
    for (const child of node.children) {
      count += countNodes(child);
    }
  }
  return count;
}

export const formatSize = formatBytes;

/** A tree opens fully expanded up to this many visible rows; past it, as many whole levels as fit. */
export const OPEN_EXPANDED_ROW_BUDGET = 2000;

/**
 * The paths to expand when a tree is first opened: every object and array, so the data is all on
 * screen — unless that would draw more than `budget` rows, in which case whole levels are opened
 * from the top while they fit (the root always opens). Paths are spelled as TreeNode spells them:
 * the root by its key, its children from an empty parent path, then `a.b` / `a[0]`.
 */
export function initialExpandedPaths(root: TreeNodeData, budget = OPEN_EXPANDED_ROW_BUDGET): Set<string> {
  const out = new Set<string>();
  const expandable = (n: TreeNodeData) => (n.type === 'object' || n.type === 'array') && !!n.children?.length;
  if (!expandable(root)) return out;
  out.add(root.key);
  let rows = 1 + root.children!.length;
  // The level being considered: each node with the path its own children are built from.
  let level = root.children!.map((c) => ({ node: c, path: buildJsonPath('', c.key, root.type as 'object' | 'array') }));
  while (level.length > 0) {
    const opening = level.filter((x) => expandable(x.node));
    const added = opening.reduce((sum, x) => sum + x.node.children!.length, 0);
    if (opening.length === 0 || rows + added > budget) break;
    rows += added;
    const next: typeof level = [];
    for (const x of opening) {
      out.add(x.path);
      for (const c of x.node.children!) {
        next.push({ node: c, path: buildJsonPath(x.path, c.key, x.node.type as 'object' | 'array') });
      }
    }
    level = next;
  }
  return out;
}
