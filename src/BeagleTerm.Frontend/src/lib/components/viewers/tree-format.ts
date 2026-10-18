/**
 * Which tree format a file is, by extension.
 *
 * Kept apart from `tree-utils` on purpose: viewer routing needs this at startup, and `tree-utils`
 * carries the `yaml` parser, which only the (lazily loaded) TreeViewer should pull in.
 */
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
