import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readdir, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { MAX_MB, checkSize, keepShownFilms, limitFrom } from './published-films.mjs';

/** A made-up built site: path -> text, or a size in bytes. */
async function site(t, files) {
  const dist = await mkdtemp(join(tmpdir(), 'published-films-'));
  t.after(() => rm(dist, { recursive: true, force: true }));
  for (const [path, content] of Object.entries(files)) {
    await mkdir(dirname(join(dist, path)), { recursive: true });
    await writeFile(join(dist, path), typeof content === 'number' ? Buffer.alloc(content) : content);
  }
  return dist;
}

test('only the films a page plays stay, whole, and nothing else of the folder', async (t) => {
  const dist = await site(t, {
    'index.html': '<source src="/beagle-term/films/landing/landing.mp4">',
    'guide/start/index.html': '<video poster="/films/guide-film/guide-film-poster.webp">',
    'films/landing/landing.mp4': 1,
    'films/landing/landing.vtt': 1,
    'films/guide-film/guide-film.webm': 1,
    'films/guide/guide.mp4': 1,
    'films/unused/unused.mp4': 1,
    'films/.commit': 'abc',
    'films/README.md': 'about /films/unused/',
  });
  await keepShownFilms(dist);
  assert.deepEqual((await readdir(join(dist, 'films'))).sort(), ['guide-film', 'landing']);
  assert.deepEqual((await readdir(join(dist, 'films/landing'))).sort(), ['landing.mp4', 'landing.vtt']);
});

test('pages that play none of the films are an error, and no film is deleted', async (t) => {
  const dist = await site(t, { 'index.html': '<p>no player</p>', 'films/a/a.mp4': 1 });
  await assert.rejects(keepShownFilms(dist), /No built page plays a film/);
  assert.deepEqual(await readdir(join(dist, 'films')), ['a']);
});

test('a site without a films folder is fine', async (t) => {
  const dist = await site(t, { 'index.html': '' });
  await keepShownFilms(dist);
  assert.equal(await checkSize(dist, 1), '0 MB, 0 MB of it 0 films');
});

test('a site over the limit fails with its size, its films and the reason', async (t) => {
  const dist = await site(t, { 'index.html': 1_000_000, 'films/a/a.mp4': 2_000_000, 'films/b/b.mp4': 2_000_000 });
  assert.equal(await checkSize(dist, 5), '5 MB, 4 MB of it 2 films');
  await assert.rejects(checkSize(dist, 4), /is 5 MB, 4 MB of it 2 films\. The limit here is 4 MB.*GitHub Pages.*1 GB/);
});

test('SITE_MAX_MB lowers the limit and never raises it', () => {
  assert.equal(limitFrom(undefined), MAX_MB);
  assert.equal(limitFrom(''), MAX_MB);
  assert.equal(limitFrom('100'), 100);
  assert.equal(limitFrom('5000'), MAX_MB);
  assert.throws(() => limitFrom('big'), /SITE_MAX_MB/);
});
