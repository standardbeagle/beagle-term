// What a build publishes of the films. scripts/fetch-films.mjs puts every film of the pinned commit into public/films/, and
// Astro copies them all into dist/; this step then deletes those no page plays, and fails the build when the site is still too
// big. GitHub Pages refuses a site over 1 GB, and that would show only at the deploy, for any change to the docs.
import { readFile, readdir, rm, stat } from 'node:fs/promises';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

/** Well below GitHub's 1 GB: the deploy adds up to 20 MB of earlier deploys' files after the build. */
export const MAX_MB = 800;

const filesIn = async (dir) =>
  (await readdir(dir, { recursive: true, withFileTypes: true })).filter((e) => e.isFile()).map((e) => join(e.parentPath, e.name));

const sizeMB = async (files) => {
  let bytes = 0;
  for (const file of files) bytes += (await stat(file)).size;
  return bytes / 1e6;
};

/** The names in `dist/films`; none when there is no such folder. */
const filmEntries = (dist) =>
  readdir(join(dist, 'films')).catch((e) => {
    if (e.code === 'ENOENT') return [];
    throw e;
  });

/**
 * Deletes from `dist/films` all but the films the built pages play. It reads the pages, not what `filmFiles` was asked for:
 * Astro's content cache can leave a page unrendered.
 * @param {string} dist
 */
export async function keepShownFilms(dist) {
  const entries = await filmEntries(dist);
  if (entries.length === 0) return;

  const shown = new Set();
  for (const page of (await filesIn(dist)).filter((f) => f.endsWith('.html'))) {
    for (const [, name] of (await readFile(page, 'utf8')).matchAll(/\/films\/([a-z0-9][a-z0-9-]*)\//g)) shown.add(name);
  }
  // More likely that the players' addresses changed than that no page plays a film; then every player would be empty.
  if (!entries.some((e) => shown.has(e))) {
    throw new Error('No built page plays a film of dist/films; published-films.mjs looks for /films/<name>/ in the pages');
  }
  for (const entry of entries) if (!shown.has(entry)) await rm(join(dist, 'films', entry), { recursive: true });
}

/**
 * Says how big the built site is; throws when it is over the limit. Call it after `keepShownFilms`.
 * @param {string} dist
 * @param {number} maxMB
 */
export async function checkSize(dist, maxMB) {
  const files = await filesIn(dist);
  const total = await sizeMB(files);
  const films = await sizeMB(files.filter((f) => f.startsWith(join(dist, 'films', '/'))));
  const size = `${total.toFixed(0)} MB, ${films.toFixed(0)} MB of it ${(await filmEntries(dist)).length} films`;
  if (total > maxMB) {
    throw new Error(
      `The built site is ${size}. The limit here is ${maxMB} MB, because GitHub Pages does not publish a site over 1 GB. ` +
        'Show fewer films, make them smaller, or serve them from somewhere else.',
    );
  }
  return size;
}

/** SITE_MAX_MB lowers the limit, to see the check fail; it cannot raise it. */
export function limitFrom(value) {
  if (!value) return MAX_MB;
  const mb = Number(value);
  if (!(mb > 0)) throw new Error(`SITE_MAX_MB is a number of megabytes, not "${value}"`);
  return Math.min(mb, MAX_MB);
}

/** Goes last in the integrations: the others still add files to dist/. */
export default function publishedFilms() {
  return {
    name: 'published-films',
    hooks: {
      /** @param {{ dir: URL, logger: { info(message: string): void } }} args */
      'astro:build:done': async ({ dir, logger }) => {
        const maxMB = limitFrom(process.env.SITE_MAX_MB);
        const dist = fileURLToPath(dir);
        await keepShownFilms(dist);
        logger.info(`the site is ${await checkSize(dist, maxMB)} (limit ${maxMB} MB)`);
      },
    },
  };
}
