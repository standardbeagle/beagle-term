// Which films scripts/demo-video/lib/check-film.sh lets through, with a stand-in ffprobe that says what each file holds.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {test} from 'node:test';
import {fileURLToPath} from 'node:url';

const script = path.join(path.dirname(fileURLToPath(import.meta.url)), '../demo-video/lib/check-film.sh');
const labels = {range: 'tv', space: 'bt470bg', primaries: 'bt709', transfer: 'iec61966-2-1'};
// As the films are: 93.1 s, the last word at 90.6 s, and in the WebM a last picture that stays for 0.9 s.
const webm = {picture: 92.2, sound: 90.56, whole: 93.1, labels: {...labels, primaries: 'unknown', transfer: 'unknown'}};
const mp4 = {picture: 93.1, sound: 90.56, whole: 93.1, labels};
const timing = 'timing report · film · 93.1s\n  segments: a 0.0-93.1\n  tail after last word: 2.5s\n  lint: clean\n';

/** What `ffprobe -of compact` prints: the packets, the streams, the file. */
function probed({picture, sound, whole, labels: l}) {
  const packets = (i, end) => [0, end / 2, end - 0.04].map((t) => `packet|stream_index=${i}|pts_time=${t}|duration_time=0.04`);
  const out = [], streams = [];
  if (picture !== undefined) {
    out.push(...packets(0, picture));
    streams.push(`stream|index=0|codec_type=video|color_range=${l.range}|color_space=${l.space}|color_transfer=${l.transfer}|color_primaries=${l.primaries}`);
  }
  if (sound !== undefined) { out.push(...packets(1, sound)); streams.push('stream|index=1|codec_type=audio'); }
  return [...out, ...streams, `format|duration=${whole}`].join('\n') + '\n';
}

/** Check a film → {code, said, length}. `ffprobe`: a script in place of the one that prints what the files hold. */
async function check(t, {webm: w = webm, mp4: m = mp4, timing: text = timing, ffprobe = 'for file; do :; done; cat "$file"', limit = '20s'} = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'demo-film-'));
  t.after(() => fs.rmSync(dir, {recursive: true, force: true}));
  fs.mkdirSync(path.join(dir, 'bin'));
  fs.writeFileSync(path.join(dir, 'bin/ffprobe'), `#!/bin/sh\n${ffprobe}\n`, {mode: 0o755});
  fs.writeFileSync(path.join(dir, 'film.webm'), probed(w));
  fs.writeFileSync(path.join(dir, 'film.mp4'), probed(m));
  fs.writeFileSync(path.join(dir, 'film.timing.txt'), text);
  const child = spawn('bash', [script, path.join(dir, 'film')],
    {env: {...process.env, PATH: `${path.join(dir, 'bin')}:${process.env.PATH}`, BEAGLE_DEMO_PROBE_TIMEOUT: limit}, timeout: 60_000});
  let said = '', length = '';
  child.stderr.on('data', (d) => { said += d; });
  child.stdout.on('data', (d) => { length += d; });
  const code = await new Promise((done) => child.on('close', done));
  return {code, said, length: length.trim()};
}
const refuses = (name, film, ...reasons) => test(name, {concurrency: true}, async (t) => {
  const {code, said, length} = await check(t, film);
  assert.equal(code, 1, said);
  assert.equal(length, '');
  for (const reason of reasons) assert.match(said, reason);
  assert.equal(said.trim().split('\n').length, reasons.length, `only what is wrong:\n${said}`);
});
const accepts = (name, film) => test(name, async (t) => {
  assert.deepEqual(await check(t, film), {code: 0, said: '', length: '93.1'});
});

accepts('a whole film', {});
accepts('sound up to the end of the film', {webm: {...webm, sound: 93.1}, mp4: {...mp4, sound: 93.12}});
accepts('a film in BT.709', {mp4: {...mp4, labels: {...labels, space: 'bt709', transfer: 'bt709'}}});

refuses('no sound in the MP4', {mp4: {...mp4, sound: undefined}}, /film\.mp4 has no sound/);
refuses('no sound in either', {webm: {...webm, sound: undefined}, mp4: {...mp4, sound: undefined}}, /film\.webm has no sound/, /film\.mp4 has no sound/);
refuses('no picture in the WebM', {webm: {...webm, picture: undefined}}, /film\.webm has no picture/);
refuses('an MP4 shorter than the WebM', {mp4: {...mp4, picture: 80, sound: 80, whole: 80}},
  /film\.mp4: its picture ends at 80 s, the film at 93\.1 s/, /film\.mp4: its sound ends at 80 s/, /film\.mp4 is 80 s long/);
refuses('a file cut short that still says its full length', {webm: {...webm, picture: 50, sound: 50}},
  /film\.webm: its picture ends at 50 s/, /film\.webm: its sound ends at 50 s/);
refuses('sound that ends before the last word', {mp4: {...mp4, sound: 88}}, /film\.mp4: its sound ends at 88 s, the last word at 90\.6 s/);
refuses('sound that ends at another time in each file', {webm: {...webm, sound: 93.1}}, /ends at 93\.1 s in the WebM and at 90\.56 s in the MP4/);
refuses('both files of another length than timing.txt', {timing: timing.replace('93.1s', '99.4s').replace('2.5s', '8.8s')},
  /film\.webm: its picture/, /film\.webm is 93\.1 s long, the film 99\.4 s/, /film\.mp4: its picture/, /film\.mp4 is 93\.1 s long/);
refuses('a timing.txt without a length', {timing: 'nothing\n'}, /film\.timing\.txt does not begin with the film's length/);
refuses('a missing label', {mp4: {...mp4, labels: {...labels, primaries: 'unknown'}}}, /film\.mp4 does not name its colour primaries/);
refuses('only the matrix named', {mp4: {...mp4, labels: {...labels, primaries: 'unknown', transfer: 'unknown'}}}, /colour primaries/, /colour transfer/);
refuses('the full range', {mp4: {...mp4, labels: {...labels, range: 'pc'}}}, /film\.mp4: its colour range is pc, not tv/);
refuses('a file ffprobe cannot read', {ffprobe: 'exit 1'}, /film\.webm: ffprobe cannot read it/, /film\.mp4: ffprobe cannot read it/);
refuses('an ffprobe that hangs', {ffprobe: 'exec sleep 60', limit: '0.3s'}, /film\.webm: ffprobe gave no answer within 0\.3s/, /film\.mp4: ffprobe gave no answer/);
