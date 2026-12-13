// Serves files that live outside site/ (the repository's assets/icon/) at fixed URLs under the base, without
// copying them into public/: the dev server answers them from the source file, and a build writes them into
// dist/. Used for what a URL must name directly (the favicon, the JSON-LD logo); everything a page imports
// goes through Vite instead.
import { copyFile, mkdir, readFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';

const TYPES = { '.svg': 'image/svg+xml', '.png': 'image/png', '.ico': 'image/x-icon' };

/** @param {{ files: Record<string, string>, root: URL }} options  files: served path -> source path (relative to root) */
export default function brandAssets({ files, root }) {
  const entries = Object.entries(files).map(([to, from]) => [to.replace(/^\//, ''), new URL(from, root)]);
  return {
    name: 'brand-assets',
    hooks: {
      'astro:config:setup': ({ config, updateConfig }) => {
        const base = config.base.replace(/\/?$/, '/');
        updateConfig({
          vite: {
            plugins: [
              {
                name: 'brand-assets-dev',
                configureServer(server) {
                  server.middlewares.use(async (req, res, next) => {
                    const path = (req.url ?? '').split('?')[0];
                    const hit = entries.find(([to]) => path === `${base}${to}`);
                    if (!hit) return next();
                    const ext = hit[0].slice(hit[0].lastIndexOf('.'));
                    res.setHeader('Content-Type', TYPES[ext] ?? 'application/octet-stream');
                    res.end(await readFile(hit[1]));
                  });
                },
              },
            ],
          },
        });
      },
      'astro:build:done': async ({ dir }) => {
        for (const [to, from] of entries) {
          const dest = new URL(to, dir);
          await mkdir(new URL('.', dest), { recursive: true });
          await copyFile(fileURLToPath(from), fileURLToPath(dest));
        }
      },
    },
  };
}
