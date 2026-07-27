import { parse as parseYaml } from 'yaml';

export interface TreeNodeData {
  key: string;
  type: 'string' | 'number' | 'boolean' | 'null' | 'object' | 'array';
  value: unknown;
  childCount: number;
  children?: TreeNodeData[];
}

export type DataFormat = 'json' | 'yaml' | 'xml';

const JSON_EXTENSIONS = ['json', 'jsonl', 'json5'];
const YAML_EXTENSIONS = ['yaml', 'yml'];
const XML_EXTENSIONS = ['xml', 'xsl', 'xsd', 'svg'];

export function detectFormat(filePath: string): DataFormat | null {
  const ext = filePath.split('.').pop()?.toLowerCase() ?? '';
  if (JSON_EXTENSIONS.includes(ext)) return 'json';
  if (YAML_EXTENSIONS.includes(ext)) return 'yaml';
  if (XML_EXTENSIONS.includes(ext)) return 'xml';
  return null;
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

export function formatSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}
