import { javascript } from '@codemirror/lang-javascript';
import { python } from '@codemirror/lang-python';
import { json } from '@codemirror/lang-json';
import { markdown } from '@codemirror/lang-markdown';
import { html } from '@codemirror/lang-html';
import { css } from '@codemirror/lang-css';
import { rust } from '@codemirror/lang-rust';
import { go } from '@codemirror/lang-go';
import { cpp } from '@codemirror/lang-cpp';
import type { Extension } from '@codemirror/state';

/**
 * Return the CodeMirror language extension for a given file path — the one rule the desktop editor
 * (`FileEditor.svelte`) and the phone's viewer and editor (`mobile/components/CodeView.svelte`) share.
 * Falls back to an empty array (no highlighting) for unknown extensions. Import it only from a lazily
 * loaded module: it brings nine language packs.
 */
export function getLanguageExtension(filePath: string): Extension | Extension[] {
  const ext = filePath.split('.').pop()?.toLowerCase();

  switch (ext) {
    // JavaScript/TypeScript
    case 'js':
    case 'mjs':
    case 'cjs':
      return javascript();
    case 'jsx':
      return javascript({ jsx: true });
    case 'ts':
    case 'mts':
    case 'cts':
      return javascript({ typescript: true });
    case 'tsx':
      return javascript({ jsx: true, typescript: true });

    // Python
    case 'py':
    case 'pyw':
    case 'pyi':
      return python();

    // Web
    case 'json':
    case 'jsonc':
      return json();
    case 'md':
    case 'markdown':
      return markdown();
    case 'html':
    case 'htm':
    case 'svelte':
    case 'vue':
      return html();
    case 'css':
    case 'scss':
    case 'less':
      return css();

    // Systems
    case 'rs':
      return rust();
    case 'go':
      return go();
    case 'c':
    case 'h':
    case 'cpp':
    case 'cc':
    case 'cxx':
    case 'hpp':
    case 'hxx':
    case 'cs':
      return cpp();

    // Config/data formats (plain text, no specific language mode)
    case 'yaml':
    case 'yml':
    case 'toml':
    case 'ini':
    case 'cfg':
    case 'conf':
    case 'env':
    case 'sh':
    case 'bash':
    case 'zsh':
    case 'fish':
    case 'ps1':
    case 'psm1':
    case 'psd1':
    case 'sql':
    case 'graphql':
    case 'proto':
    case 'dockerfile':
    case 'makefile':
    case 'gitignore':
    case 'editorconfig':
    case 'log':
    case 'csv':
    case 'txt':
    case 'xml':
      return [];

    default:
      return [];
  }
}

/** Map of file extensions to human-readable language names. */
export function getLanguageName(filePath: string): string {
  const ext = filePath.split('.').pop()?.toLowerCase();
  const baseName = filePath.split('/').pop()?.split('\\').pop()?.toLowerCase();

  // Handle extensionless files by base name
  if (baseName === 'dockerfile') return 'Dockerfile';
  if (baseName === 'makefile') return 'Makefile';

  switch (ext) {
    case 'js': case 'mjs': case 'cjs': return 'JavaScript';
    case 'jsx': return 'JSX';
    case 'ts': case 'mts': case 'cts': return 'TypeScript';
    case 'tsx': return 'TSX';
    case 'py': case 'pyw': case 'pyi': return 'Python';
    case 'json': case 'jsonc': return 'JSON';
    case 'md': case 'markdown': return 'Markdown';
    case 'html': case 'htm': return 'HTML';
    case 'svelte': return 'Svelte';
    case 'vue': return 'Vue';
    case 'css': return 'CSS';
    case 'scss': return 'SCSS';
    case 'less': return 'Less';
    case 'rs': return 'Rust';
    case 'go': return 'Go';
    case 'c': case 'h': return 'C';
    case 'cpp': case 'cc': case 'cxx': case 'hpp': case 'hxx': return 'C++';
    case 'cs': return 'C#';
    case 'java': return 'Java';
    case 'yaml': case 'yml': return 'YAML';
    case 'toml': return 'TOML';
    case 'ini': case 'cfg': case 'conf': return 'Config';
    case 'env': return 'Env';
    case 'sh': case 'bash': return 'Bash';
    case 'zsh': return 'Zsh';
    case 'fish': return 'Fish';
    case 'ps1': case 'psm1': case 'psd1': return 'PowerShell';
    case 'sql': return 'SQL';
    case 'graphql': return 'GraphQL';
    case 'proto': return 'Protocol Buffers';
    case 'xml': return 'XML';
    case 'log': return 'Log';
    case 'csv': return 'CSV';
    case 'txt': return 'Plain Text';
    case 'gitignore': return 'Git Ignore';
    case 'editorconfig': return 'EditorConfig';
    default: return 'Text';
  }
}
