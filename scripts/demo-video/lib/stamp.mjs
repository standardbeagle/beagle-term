// Skips a build step whose inputs and results are those of its last success.
//
//   const step = {name: 'bctl', repo, stamps: dir, inputs: ['tools/bctl'], settings: {go: '1.26'}, outputs: ['tools/bctl/out']};
//   if (ensure(step, () => build())) ...   // true: it ran; false: nothing had changed
//
// The stamp holds a hash of the inputs (contents, uncommitted and untracked files included; files git ignores are not
// seen) with the settings, and the name, size and time of every file it made. It goes before the step runs and comes back
// after it succeeded, so a step that failed or was killed runs again. Whatever can't be read means: run.
import {execFileSync} from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';

const stampFile = (step) => path.join(step.stamps, `${step.name}.stamp`);

/** What the step would be built from now: git pathspecs of `repo`, and the flags, versions and variables that change the result. */
export function inputHash({repo, inputs, settings = {}}) {
  const listed = execFileSync('git', ['ls-files', '-z', '--cached', '--others', '--exclude-standard', '--', ...inputs],
    {cwd: repo, encoding: 'utf8', maxBuffer: 1 << 28, stdio: ['ignore', 'pipe', 'pipe']});
  const files = [...new Set(listed.split('\0').filter(Boolean))].sort();
  if (!files.length) throw new Error(`no inputs: ${inputs.join(' ')}`);
  const hash = crypto.createHash('sha256').update(JSON.stringify(Object.entries(settings).sort()));
  for (const file of files) {
    const at = path.join(repo, file), stat = fs.lstatSync(at, {throwIfNoEntry: false});
    if (!stat) continue;   // deleted, and not yet in git: as if it had never been there
    const content = stat.isSymbolicLink() ? fs.readlinkSync(at) : fs.readFileSync(at);
    hash.update(`\0${file}\0${stat.mode & 0o111 ? 'x' : '-'}${content.length}\0`).update(content);
  }
  return hash.digest('hex');
}

/** Name, size and time of every file the step made. An output is a file or a folder; `others` are written there by something else. */
function resultHash({repo, outputs, others = []}) {
  const hash = crypto.createHash('sha256');
  const not = new Set(others.map((f) => path.resolve(repo, f)));
  const add = (at) => {
    if (not.has(at)) return;
    const stat = fs.statSync(at);   // a missing output throws
    if (stat.isDirectory()) for (const f of fs.readdirSync(at).sort()) add(path.join(at, f));
    else hash.update(`${at}\0${stat.size}\0${stat.mtimeMs}\0`);
  };
  for (const f of outputs) add(path.resolve(repo, f));
  return hash.digest('hex');
}

export function isCurrent(step) {
  try {
    const was = JSON.parse(fs.readFileSync(stampFile(step), 'utf8'));
    return was.inputs === inputHash(step) && was.results === resultHash(step);
  } catch {
    return false;
  }
}

/** Runs `build` unless the step is current. Returns whether it ran. */
export function ensure(step, build) {
  if (isCurrent(step)) return false;
  const file = stampFile(step);
  fs.rmSync(file, {force: true});
  let inputs = null;
  const everyTime = (e) => console.error(`[stamp] ${step.name} will be built next time too: ${e.message.trim()}`);
  try { inputs = inputHash(step); } catch (e) { everyTime(e); }
  build();
  try {
    // Of the inputs as they were before: what changes during the build is built next time.
    if (inputs) {
      const results = resultHash(step);
      fs.mkdirSync(step.stamps, {recursive: true});
      fs.writeFileSync(`${file}.new`, JSON.stringify({inputs, results}));
      fs.renameSync(`${file}.new`, file);
    }
  } catch (e) { everyTime(e); }
  return true;
}
