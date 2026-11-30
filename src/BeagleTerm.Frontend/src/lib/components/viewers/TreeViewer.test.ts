import { describe, it, expect } from 'vitest';
import { detectFormat, buildTree, filterTree, countNodes, formatSize, buildJsonPath, initialExpandedPaths } from './tree-utils';


/**
 * TreeViewer + tree-utils test suite.
 *
 * Tests the pure-function logic:
 *   detectFormat   - file extension to format mapping
 *   buildTree      - converts parsed data into TreeNodeData
 *   filterTree     - search/filter within the tree
 *   countNodes     - total node count
 *   buildJsonPath  - path construction for copy-to-clipboard
 *   formatSize     - human-readable byte size
 *
 * Since the test environment is node (no DOM), we test
 * derivation logic and helper functions directly.
 */

describe('TreeViewer detectFormat', () => {
  it('detects JSON extensions', () => {
    expect(detectFormat('data.json')).toBe('json');
    // One JSON document per line is not one tree: JSON Lines reads as text.
    expect(detectFormat('log.jsonl')).toBeNull();
    expect(detectFormat('config.json5')).toBe('json');
  });

  it('detects YAML extensions', () => {
    expect(detectFormat('config.yaml')).toBe('yaml');
    expect(detectFormat('docker-compose.yml')).toBe('yaml');
  });

  it('detects XML extensions', () => {
    expect(detectFormat('page.xml')).toBe('xml');
    expect(detectFormat('style.xsl')).toBe('xml');
    expect(detectFormat('schema.xsd')).toBe('xml');
    expect(detectFormat('icon.svg')).toBe('xml');
  });

  it('returns null for unsupported extensions', () => {
    expect(detectFormat('main.ts')).toBeNull();
    expect(detectFormat('photo.png')).toBeNull();
    expect(detectFormat('README.md')).toBeNull();
  });

  it('handles paths with directories', () => {
    expect(detectFormat('/home/user/config.json')).toBe('json');
    expect(detectFormat('C:/Users/dev/data.yaml')).toBe('yaml');
  });

  it('is case-insensitive on extension', () => {
    expect(detectFormat('DATA.JSON')).toBe('json');
    expect(detectFormat('config.YAML')).toBe('yaml');
    expect(detectFormat('page.XML')).toBe('xml');
  });
});

describe('TreeViewer buildTree', () => {
  it('builds tree from simple object', () => {
    const tree = buildTree({ name: 'Alice', age: 30 }, 'root');
    expect(tree.key).toBe('root');
    expect(tree.type).toBe('object');
    expect(tree.childCount).toBe(2);
    expect(tree.children).toHaveLength(2);
    expect(tree.children![0].key).toBe('name');
    expect(tree.children![0].type).toBe('string');
    expect(tree.children![0].value).toBe('Alice');
    expect(tree.children![1].key).toBe('age');
    expect(tree.children![1].type).toBe('number');
    expect(tree.children![1].value).toBe(30);
  });

  it('builds tree from array', () => {
    const tree = buildTree([1, 2, 3], 'root');
    expect(tree.type).toBe('array');
    expect(tree.childCount).toBe(3);
    expect(tree.children![0].key).toBe('0');
    expect(tree.children![0].type).toBe('number');
    expect(tree.children![0].value).toBe(1);
  });

  it('handles null values', () => {
    const tree = buildTree({ key: null }, 'root');
    expect(tree.children![0].type).toBe('null');
    expect(tree.children![0].value).toBeNull();
  });

  it('handles boolean values', () => {
    const tree = buildTree({ active: true, deleted: false }, 'root');
    expect(tree.children![0].type).toBe('boolean');
    expect(tree.children![0].value).toBe(true);
    expect(tree.children![1].type).toBe('boolean');
    expect(tree.children![1].value).toBe(false);
  });

  it('handles nested objects', () => {
    const data = {
      user: {
        name: 'Bob',
        address: {
          city: 'NYC',
        },
      },
    };
    const tree = buildTree(data, 'root');
    expect(tree.children![0].key).toBe('user');
    expect(tree.children![0].type).toBe('object');
    expect(tree.children![0].children![1].key).toBe('address');
    expect(tree.children![0].children![1].children![0].value).toBe('NYC');
  });

  it('handles empty object', () => {
    const tree = buildTree({}, 'root');
    expect(tree.type).toBe('object');
    expect(tree.childCount).toBe(0);
    expect(tree.children).toHaveLength(0);
  });

  it('handles empty array', () => {
    const tree = buildTree([], 'root');
    expect(tree.type).toBe('array');
    expect(tree.childCount).toBe(0);
    expect(tree.children).toHaveLength(0);
  });

  it('handles mixed arrays', () => {
    const tree = buildTree([1, 'two', true, null], 'root');
    expect(tree.children![0].type).toBe('number');
    expect(tree.children![1].type).toBe('string');
    expect(tree.children![2].type).toBe('boolean');
    expect(tree.children![3].type).toBe('null');
  });

  it('handles undefined as null', () => {
    const tree = buildTree(undefined, 'root');
    expect(tree.type).toBe('null');
  });

  it('handles primitive root values', () => {
    expect(buildTree('hello', 'root').type).toBe('string');
    expect(buildTree(42, 'root').type).toBe('number');
    expect(buildTree(true, 'root').type).toBe('boolean');
    expect(buildTree(null, 'root').type).toBe('null');
  });
});

describe('TreeViewer filterTree', () => {
  const tree = buildTree(
    {
      users: [
        { name: 'Alice', role: 'admin' },
        { name: 'Bob', role: 'user' },
      ],
      config: { debug: true },
    },
    'root',
  );

  it('matches key names', () => {
    expect(filterTree(tree, 'users')).toBe(true);
    expect(filterTree(tree, 'config')).toBe(true);
    expect(filterTree(tree, 'debug')).toBe(true);
  });

  it('matches string values', () => {
    expect(filterTree(tree, 'Alice')).toBe(true);
    expect(filterTree(tree, 'admin')).toBe(true);
  });

  it('matches case-insensitively', () => {
    expect(filterTree(tree, 'alice')).toBe(true);
    expect(filterTree(tree, 'ADMIN')).toBe(true);
  });

  it('returns false for non-matching terms', () => {
    expect(filterTree(tree, 'nonexistent')).toBe(false);
    expect(filterTree(tree, 'zzz')).toBe(false);
  });

  it('matches nested values', () => {
    expect(filterTree(tree, 'Bob')).toBe(true);
  });

  it('matches boolean values as strings', () => {
    expect(filterTree(tree, 'true')).toBe(true);
  });
});

describe('TreeViewer countNodes', () => {
  it('counts single node', () => {
    const tree = buildTree('hello', 'root');
    expect(countNodes(tree)).toBe(1);
  });

  it('counts flat object', () => {
    const tree = buildTree({ a: 1, b: 2, c: 3 }, 'root');
    // root + 3 children = 4
    expect(countNodes(tree)).toBe(4);
  });

  it('counts nested structure', () => {
    const tree = buildTree({ a: { b: { c: 1 } } }, 'root');
    // root -> a -> b -> c = 4
    expect(countNodes(tree)).toBe(4);
  });

  it('counts arrays', () => {
    const tree = buildTree([1, 2, 3], 'root');
    // root + 3 elements = 4
    expect(countNodes(tree)).toBe(4);
  });
});

describe('TreeViewer buildJsonPath', () => {
  it('builds root-level object path', () => {
    expect(buildJsonPath('', 'name', 'object')).toBe('name');
  });

  it('builds nested object path', () => {
    expect(buildJsonPath('user', 'name', 'object')).toBe('user.name');
  });

  it('builds array index path', () => {
    expect(buildJsonPath('items', '0', 'array')).toBe('items[0]');
  });

  it('builds deeply nested path', () => {
    expect(buildJsonPath('data.users[0]', 'name', 'object')).toBe('data.users[0].name');
  });
});

describe('TreeViewer formatSize', () => {
  it('formats bytes', () => {
    expect(formatSize(0)).toBe('0 B');
    expect(formatSize(512)).toBe('512 B');
    expect(formatSize(1023)).toBe('1023 B');
  });

  it('formats kilobytes', () => {
    expect(formatSize(1024)).toBe('1.0 KB');
    expect(formatSize(1536)).toBe('1.5 KB');
    expect(formatSize(10240)).toBe('10.0 KB');
  });

  it('formats megabytes', () => {
    expect(formatSize(1048576)).toBe('1.0 MB');
    expect(formatSize(5242880)).toBe('5.0 MB');
  });

  it('formats gigabytes as GB, not thousands of MB', () => {
    expect(formatSize(1024 ** 3)).toBe('1.00 GB');
    expect(formatSize(1.5 * 1024 ** 3)).toBe('1.50 GB');
  });
});

describe('TreeViewer initialExpandedPaths', () => {
  it('opens every object and array, spelled as the tree spells their paths', () => {
    const root = buildTree({ a: { b: [1, { c: 2 }] }, d: 3, e: [] }, 'file.json');
    expect([...initialExpandedPaths(root)].sort()).toEqual(['a', 'a.b', 'a.b[1]', 'file.json'].sort());
  });

  it('a root array keeps its index paths', () => {
    const root = buildTree([{ x: 1 }], 'list.json');
    expect([...initialExpandedPaths(root)].sort()).toEqual(['[0]', 'list.json']);
  });

  it('past the row budget opens only the levels that fit, and always the root', () => {
    const wide = Object.fromEntries(Array.from({ length: 5 }, (_, i) => [`k${i}`, Array.from({ length: 10 }, (_, j) => j)]));
    const root = buildTree(wide, 'big.json');
    expect([...initialExpandedPaths(root, 20)]).toEqual(['big.json']);
    expect(initialExpandedPaths(root, 100).size).toBe(6);
  });
});
