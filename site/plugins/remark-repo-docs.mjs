// Renders the repository's `docs/` folder the way Docusaurus did, inside Starlight.
//
// 1. Starlight prints the page title as the h1, so the file's own leading `# heading` (which Docusaurus
//    used as the title) is dropped instead of appearing twice.
// 2. Links are written for GitHub readers: `../features/checks.md#anchor`. Docusaurus turned a link to a
//    page into its route; this does the same, and sends a link to anything the site does not publish
//    (design records, source files, the JSON schema) to the file on GitHub instead of a 404.
//    Root-relative links such as `/features/widgets` meant a docs route but never carried the `/docs`
//    prefix, so they 404ed on the Docusaurus site; they are resolved against the docs folder too.
import { existsSync, statSync } from 'node:fs';
import { dirname, relative, resolve, sep } from 'node:path';
import { REPO_ONLY } from './repo-docs-meta.mjs';

const PAGE_EXT = /\.mdx?$/;

function walk(node, fn, parent) {
  fn(node, parent);
  if (node.children) for (const child of [...node.children]) walk(child, fn, node);
}

/**
 * @param {{ docsDir: string, base: string, prefix: string, repoUrl: string, branch?: string }} options
 *   docsDir: absolute path of the repository's docs folder; base: the site's base path (`/beagle-term`);
 *   prefix: the route prefix of the developer docs (`docs`); repoUrl: `https://github.com/<owner>/<repo>`.
 */
export default function remarkRepoDocs({ docsDir, base, prefix, repoUrl, branch = 'main' }) {
  const repoRoot = resolve(docsDir, '..');
  const siteBase = base.replace(/\/$/, '');

  const published = (abs) => {
    const rel = relative(docsDir, abs).split(sep).join('/');
    if (rel.startsWith('..')) return false;
    const repoOnly = REPO_ONLY.some((g) => (g.endsWith('/**') ? rel.startsWith(g.slice(0, -2)) : rel === g));
    if (repoOnly) return false;
    return PAGE_EXT.test(abs) && existsSync(abs);
  };
  const routeOf = (abs) => {
    const rel = relative(docsDir, abs).split(sep).join('/').replace(PAGE_EXT, '');
    const slug = rel === 'index' ? '' : rel.replace(/\/index$/, '').toLowerCase();
    return `${siteBase}/${prefix}/${slug ? `${slug}/` : ''}`;
  };
  const githubOf = (abs) => {
    const rel = relative(repoRoot, abs).split(sep).join('/');
    const kind = existsSync(abs) && statSync(abs).isDirectory() ? 'tree' : 'blob';
    return `${repoUrl}/${kind}/${branch}/${rel}`;
  };
  /** A path with no extension names a page if `<path>.md`, `<path>.mdx` or `<path>/index.md(x)` exists. */
  const pageFor = (abs) => {
    if (PAGE_EXT.test(abs)) return published(abs) ? abs : undefined;
    for (const candidate of [`${abs}.md`, `${abs}.mdx`, `${abs}/index.md`, `${abs}/index.mdx`]) {
      if (published(candidate)) return candidate;
    }
    return undefined;
  };

  const rewrite = (url, file) => {
    if (!url || /^[a-z][a-z0-9+.-]*:/i.test(url) || url.startsWith('#') || url.startsWith('//')) return url;
    const [, path, suffix = ''] = url.match(/^([^?#]*)(.*)$/);
    if (!path) return url;
    if (path.startsWith('/')) {
      if (path === siteBase || path.startsWith(`${siteBase}/`)) return url;
      const page = pageFor(resolve(docsDir, `.${path.replace(/\/$/, '')}`));
      return page ? routeOf(page) + suffix : url;
    }
    const abs = resolve(dirname(file), path);
    const page = pageFor(abs.replace(/\/$/, ''));
    if (page) return routeOf(page) + suffix;
    if (!relative(repoRoot, abs).startsWith('..') && existsSync(abs)) return githubOf(abs) + suffix;
    return url;
  };

  return (tree, vfile) => {
    const file = vfile.path ?? vfile.history?.[0];
    if (!file || relative(docsDir, file).startsWith('..')) return;

    const firstHeading = tree.children.find((n) => n.type === 'heading');
    if (firstHeading?.depth === 1) tree.children.splice(tree.children.indexOf(firstHeading), 1);

    walk(tree, (node) => {
      if ((node.type === 'link' || node.type === 'definition') && typeof node.url === 'string') {
        node.url = rewrite(node.url, file);
      }
    });
  };
}
