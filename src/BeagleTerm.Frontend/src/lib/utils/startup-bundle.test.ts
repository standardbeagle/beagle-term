import { describe, it, expect } from 'vitest';
import { posix } from 'node:path';

/**
 * Keeps the heavy libraries out of the startup bundle.
 *
 * CodeMirror, marked + KaTeX + DOMPurify, and yaml were all imported statically once, which put
 * ~1.2 MB of minified code in the main chunk that every launch parsed before the first prompt,
 * although none of it is used until an editor, an agent chat or a tree viewer opens. They are now
 * reached only through `import()` (`lazy-components.ts`, `markdown-renderer.svelte.ts`). One
 * static import from startup code would quietly pull a whole library back in — the build still
 * passes, it just gets slower — so this pins it.
 */

const sources = import.meta.glob<string>('/src/**/*.{ts,svelte}', {
  query: '?raw',
  import: 'default',
  eager: true,
});

const HEAVY_PACKAGES = [/^@codemirror\//, /^codemirror$/, /^@lezer\//, /^katex(\/|$)/, /^marked$/, /^yaml$/, /^dompurify$/, /^mermaid(\/|$)/];

/** Modules allowed to import a heavy package, or one another. Everything else must not. */
const HEAVY_MODULES = new Set([
  '/src/lib/components/FileEditor.svelte',
  '/src/lib/components/file-editor/code-view.ts',
  // The phone's file viewer and editor, loaded by FileBrowser.svelte when a file opens.
  '/src/mobile/components/CodeView.svelte',
  '/src/lib/theme/codemirror-theme.ts',
  '/src/lib/utils/language-detect.ts',
  '/src/lib/utils/markdown.ts',
  '/src/lib/utils/rich-blocks.ts',
  '/src/lib/components/viewers/tree-utils.ts',
  '/src/lib/components/viewers/TreeViewer.svelte',
  '/src/lib/components/viewers/MarkdownViewer.svelte',
]);

const isTest = (file: string) => /\.test\.ts$/.test(file);

/** Value imports and re-exports only: `import type` / `export type` are erased. */
function staticSpecifiers(source: string): string[] {
  const out: string[] = [];
  const fromClause = /^\s*(?:import|export)\s+(?!type\b)[^'";]*?\sfrom\s+['"]([^'"]+)['"]/gm;
  const bare = /^\s*import\s+['"]([^'"]+)['"]/gm;
  for (const re of [fromClause, bare]) {
    for (const m of source.matchAll(re)) out.push(m[1]);
  }
  return out;
}

function resolveLocal(fromFile: string, spec: string): string | null {
  let base: string;
  if (spec.startsWith('$lib/')) base = '/src/lib/' + spec.slice('$lib/'.length);
  else if (spec.startsWith('.')) base = posix.join(posix.dirname(fromFile), spec);
  else return null;
  for (const candidate of [base, `${base}.ts`, `${base}.svelte.ts`, `${base}/index.ts`]) {
    if (candidate in sources) return candidate;
  }
  return null;
}

describe('startup bundle', () => {
  const production = Object.keys(sources).filter((f) => !isTest(f));

  it('sees the sources it is guarding', () => {
    for (const file of HEAVY_MODULES) expect(production, file).toContain(file);
  });

  it('imports heavy packages only from the lazily loaded modules', () => {
    const offenders = production.flatMap((file) =>
      HEAVY_MODULES.has(file)
        ? []
        : staticSpecifiers(sources[file])
            .filter((spec) => HEAVY_PACKAGES.some((re) => re.test(spec)))
            .map((spec) => `${file} -> ${spec}`)
    );
    expect(offenders).toEqual([]);
  });

  it('reaches the lazily loaded modules only through import(), never statically', () => {
    const offenders = production.flatMap((file) =>
      HEAVY_MODULES.has(file)
        ? []
        : staticSpecifiers(sources[file])
            .map((spec) => resolveLocal(file, spec))
            .filter((target): target is string => target !== null && HEAVY_MODULES.has(target))
            .map((target) => `${file} -> ${target}`)
    );
    expect(offenders).toEqual([]);
  });

  it('loads mermaid only from the diagram drawer, and only through import()', () => {
    const importers = production.filter((file) => /\bimport\(\s*['"]mermaid['"]\s*\)/.test(sources[file]));
    expect(importers).toEqual(['/src/lib/utils/rich-blocks.ts']);
    expect(staticSpecifiers(sources['/src/lib/utils/rich-blocks.ts']).filter((s) => /^mermaid/.test(s))).toEqual([]);
  });

  it('opens Settings and the planning pages only through import(): nothing at startup reaches them statically', () => {
    const panels = new Set([
      '/src/lib/components/SettingsOverlay.svelte',
      '/src/lib/components/plan/PlanHost.svelte',
    ]);
    for (const file of panels) expect(production, file).toContain(file);
    const offenders = production.flatMap((file) =>
      staticSpecifiers(sources[file])
        .map((spec) => resolveLocal(file, spec))
        .filter((target): target is string => target !== null && panels.has(target))
        .map((target) => `${file} -> ${target}`)
    );
    expect(offenders).toEqual([]);
  });
});
