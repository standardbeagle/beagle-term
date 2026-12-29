#!/usr/bin/env node
/**
 * The browser of claude-accounts.spec.ts. It writes down what it was opened with (`opened.log`), and where the spec says who a
 * profile is signed in as (`profiles.json`) it stands in for the user pressing Authorize there.
 */
import fs from 'node:fs';
import path from 'node:path';
const dir = process.env.BEAGLE_FAKE_CLAUDE_DIR;
const args = process.argv.slice(2);
const profile = args.find((a) => a.startsWith('--profile-directory='))?.split('=')[1];
// Through chrome.cmd the arguments stop at the first `&`.
const url = new URL(process.env.FAKE_CHROME_LINE?.match(/https:\/\/[^\s"]+/)?.[0] ?? args.at(-1));
fs.appendFileSync(path.join(dir, 'opened.log'), `${profile} ${url.origin}${url.pathname}\n`);
let who;
try { who = JSON.parse(fs.readFileSync(path.join(dir, 'profiles.json'), 'utf8'))[profile]; } catch { /* nobody presses */ }
const back = url.searchParams.get('redirect_uri');
if (who && back) await fetch(`${back.replace('localhost', '127.0.0.1')}?code=${encodeURIComponent(who)}&state=${url.searchParams.get('state')}`);
