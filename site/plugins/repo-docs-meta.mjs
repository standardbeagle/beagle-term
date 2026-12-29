// Frontmatter for the developer docs (the repository's `docs/` folder), which were written for Docusaurus
// and for readers on GitHub: most files have no frontmatter at all, and those that do use Docusaurus keys.

/** Globs under docs/ that stay repo-only: design records, marketing drafts, audit reports, the folder's README. */
export const REPO_ONLY = ['design/**', 'marketing/**', 'content/**', 'reports/**', 'README.md'];

/** Lines of a Markdown file outside fenced code blocks, with their fence state already applied. */
function* proseLines(source) {
  let fence = null;
  for (const line of source.replace(/^---\r?\n[\s\S]*?\r?\n---\r?\n/, '').split(/\r?\n/)) {
    const m = line.match(/^\s*(```+|~~~+)/);
    if (m) {
      if (!fence) fence = m[1][0];
      else if (m[1][0] === fence) fence = null;
      yield { line, code: true };
      continue;
    }
    yield { line, code: fence !== null };
  }
}

/** Inline Markdown reduced to its text. */
export function plainText(md) {
  return md
    .replace(/!\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/\[([^\]]+)\]\([^)]*\)/g, '$1')
    .replace(/<[^>]+>/g, '')
    .replace(/[`*_]+/g, '')
    .replace(/\s+/g, ' ')
    .trim();
}

/** The text of the first `# heading`, as Docusaurus used for a page without a `title`. */
export function firstHeading(source) {
  for (const { line, code } of proseLines(source)) {
    if (code) continue;
    const m = line.match(/^#\s+(.+?)\s*#*\s*$/);
    if (m) return plainText(m[1]);
  }
  return undefined;
}

/** The first paragraph of prose, cut at a word boundary to fit a meta description. */
export function firstParagraph(source, max = 160) {
  const para = [];
  for (const { line, code } of proseLines(source)) {
    if (code) {
      if (para.length) break;
      continue;
    }
    const t = line.trim();
    if (!t) {
      if (para.length) break;
      continue;
    }
    if (/^(#|\||<|>|[-*+] |\d+\. |!\[|:::|import |export )/.test(t)) {
      if (para.length) break;
      continue;
    }
    para.push(t);
  }
  const text = plainText(para.join(' '));
  if (!text) return undefined;
  if (text.length <= max) return text;
  const cut = text.slice(0, max - 1);
  return `${cut.slice(0, cut.lastIndexOf(' ') > 80 ? cut.lastIndexOf(' ') : cut.length).replace(/[,;:.]$/, '')}…`;
}

/** Starlight frontmatter for a developer docs page, from its Docusaurus frontmatter and its text. */
export function docsMeta(data, source) {
  const { id: _id, slug: _slug, sidebar_label, sidebar_position, ...rest } = data ?? {};
  const out = { ...rest };
  out.title ??= firstHeading(source) ?? 'Untitled';
  out.description ??= firstParagraph(source);
  if (out.description === undefined) delete out.description;
  if (sidebar_label !== undefined || sidebar_position !== undefined) {
    out.sidebar = {
      ...(rest.sidebar ?? {}),
      ...(sidebar_label !== undefined ? { label: String(sidebar_label) } : {}),
      ...(sidebar_position !== undefined ? { order: Number(sidebar_position) } : {}),
    };
  }
  return out;
}
