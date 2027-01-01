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
 * (`file-editor/code-view.ts`) and the phone's viewer and editor (`mobile/components/CodeView.svelte`) share.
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
