import { readFile } from 'node:fs/promises';
import { glob, type Loader, type LoaderContext } from 'astro/loaders';
import { docsMeta } from '../../plugins/repo-docs-meta.mjs';

/** Route prefix of the developer docs: `docs/api/messages` is served at `<base>/docs/api/messages/`. */
export const DEV_DOCS_PREFIX = 'docs';

/**
 * The developer docs, read from the repository's `docs/` folder (relative to the site root).
 *
 * Design records (`design/`) and the folder's README are written for the repo's readers, not the site's,
 * as they were under Docusaurus. Ids are path-based and ignore Docusaurus' `id:` / `slug:` frontmatter, so a
 * page's URL is its path; the one page whose Docusaurus `id` differed keeps its old URL as a redirect
 * (see `redirects.mjs`).
 */
export function repoDocsLoader(): Loader {
  const inner = glob({
    base: '../docs',
    // design/, marketing/ (launch plans, unreleased drafts) and content/ (the site's own IA plan) are
    // working documents for the repo's readers, never pages.
    pattern: ['**/*.{md,mdx}', '!design/**', '!marketing/**', '!content/**', '!README.md'],
    generateId: ({ entry }) => {
      const path = entry.replace(/\.mdx?$/, '');
      const slug = path === 'index' ? '' : path.replace(/\/index$/, '');
      return slug ? `${DEV_DOCS_PREFIX}/${slug.toLowerCase()}` : DEV_DOCS_PREFIX;
    },
  });
  return {
    name: 'repo-docs-loader',
    load: (context) =>
      inner.load({
        ...context,
        // Docusaurus derived a page's title from its first `# heading` and its description from the
        // first paragraph; Starlight requires both up front. Fill them from the file, and map the
        // Docusaurus sidebar keys to Starlight's.
        parseData: async (props) => {
          const source = props.filePath ? await readFile(props.filePath, 'utf-8') : '';
          return context.parseData({ ...props, data: docsMeta(props.data, source) });
        },
      }),
  };
}

/**
 * Several loaders feeding one collection. Each glob loader deletes every entry it did not see on its
 * pass ("untouched entries"), so each one is shown only the keys it owns, or the second would delete
 * the first's pages.
 */
export function unionLoader(parts: { loader: Loader; owns: (id: string) => boolean }[]): Loader {
  return {
    name: 'union-loader',
    load: async (context: LoaderContext) => {
      for (const { loader, owns } of parts) {
        const store = new Proxy(context.store, {
          get(target, prop) {
            if (prop === 'keys') return () => target.keys().filter(owns);
            const value = Reflect.get(target, prop, target);
            return typeof value === 'function' ? value.bind(target) : value;
          },
        });
        await loader.load({ ...context, store });
      }
    },
  };
}
