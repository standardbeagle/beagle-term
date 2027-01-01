// Puts the films of one pinned commit of the films' repository (films.json) into public/films/, where the pages play them.
// `npm run build` and `npm run dev` run it first; it downloads only when the pinned commit has changed.
import { execFile } from 'node:child_process';
import { mkdir, mkdtemp, readFile, readdir, rename, rm, writeFile } from 'node:fs/promises';
import { createWriteStream } from 'node:fs';
import { join } from 'node:path';
import { Readable } from 'node:stream';
import { pipeline } from 'node:stream/promises';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

const site = fileURLToPath(new URL('..', import.meta.url));
const films = join(site, 'public', 'films');
const { repo, commit } = JSON.parse(await readFile(join(site, 'films.json'), 'utf8'));
if (!/^[\w.-]+\/[\w.-]+$/.test(repo) || !/^[0-9a-f]{40}$/.test(commit)) {
  throw new Error('films.json: "repo" is <owner>/<name> and "commit" a full commit id, never a branch');
}

const stamp = join(films, '.commit');
if ((await readFile(stamp, 'utf8').catch(() => '')) === commit) process.exit(0);

// Unpacked beside its place and renamed, so a stopped download never leaves half a set behind.
await mkdir(join(site, 'public'), { recursive: true });
const work = await mkdtemp(join(site, '.films-'));
try {
  const url = `https://codeload.github.com/${repo}/tar.gz/${commit}`;
  const answer = await fetch(url, { signal: AbortSignal.timeout(300_000) });
  if (!answer.ok) throw new Error(`${url} answered ${answer.status}`);
  const archive = join(work, 'films.tar.gz');
  await pipeline(Readable.fromWeb(answer.body), createWriteStream(archive));
  const unpacked = join(work, 'films');
  await mkdir(unpacked);
  await promisify(execFile)('tar', ['-xzf', 'films.tar.gz', '--strip-components=1', '-C', 'films'], { cwd: work });
  await writeFile(join(unpacked, '.commit'), commit);
  await rm(films, { recursive: true, force: true });
  await rename(unpacked, films);
  const count = (await readdir(films, { withFileTypes: true })).filter((e) => e.isDirectory()).length;
  console.log(`films: ${count} from ${repo} at ${commit.slice(0, 10)}`);
} finally {
  await rm(work, { recursive: true, force: true });
}
