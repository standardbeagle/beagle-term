#!/usr/bin/env node
/**
 * A stand-in for Claude Code's sign-in, for claude-accounts.spec.ts. No network, no account. State is in BEAGLE_FAKE_CLAUDE_DIR
 * (scripts/start-backend.ps1 -FakeClaudeAccounts): `signed-in.json` maps a config folder ("default" or its path) to an email.
 *   claude auth status --json     that folder's account
 *   claude auth login ...         opens a callback port, hands $BROWSER the link, and signs in as the `code` that comes back
 *   claude                        a session stopped on its limit; `continue` makes it work, on whoever the folder is then
 */
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';

const dir = process.env.BEAGLE_FAKE_CLAUDE_DIR;
const file = path.join(dir ?? '.', 'signed-in.json');
const folder = process.env.CLAUDE_CONFIG_DIR ?? 'default';
const all = () => { try { return JSON.parse(fs.readFileSync(file, 'utf8')); } catch { return {}; } };
const args = process.argv.slice(2);

if (args[0] === 'auth' && args[1] === 'status') {
  const email = all()[folder];
  console.log(JSON.stringify(email ? { loggedIn: true, authMethod: 'claude.ai', email } : { loggedIn: false, authMethod: 'none' }, null, 2));
} else if (args[0] === 'auth' && args[1] === 'login') {
  const server = http.createServer((req, res) => {
    const code = new URL(req.url, 'http://localhost').searchParams.get('code');
    res.writeHead(code ? 200 : 404).end('ok');
    if (!code) return;
    fs.writeFileSync(file, JSON.stringify({ ...all(), [folder]: code }));
    res.on('finish', () => process.exit(0));
  });
  server.listen(0, '127.0.0.1', () => {
    const back = encodeURIComponent(`http://localhost:${server.address().port}/callback`);
    spawnSync(process.env.BROWSER, [
      `https://claude.ai/oauth/authorize?client_id=9d1c250a-e61b-44d9-88ed-5944d1962f5e&response_type=code&redirect_uri=${back}&state=s1`
    ], { stdio: 'ignore' });
  });
} else if (args.length === 0) {
  // The daemon types only into an input box it can see: two rules with the glyph between them, the cursor behind it.
  const rule = '\u2500'.repeat(40);
  const show = (text) => process.stdout.write(`\x1b[2J\x1b[H${text}\r\n\r\n${rule}\r\n\u276f \r\n${rule}\x1b[A\x1b[3G`);
  show(`\u25cf Fake Claude on ${all()[folder]}\r\n  \u23bf  You've hit your weekly limit`);
  process.stdin.setRawMode?.(true);
  let line = '';
  process.stdin.on('data', (d) => {
    for (const ch of d.toString()) {
      if (ch === '\x03') process.exit(0);
      if (ch !== '\r') { line += ch; process.stdout.write(ch); continue; }
      show(`> ${line}\r\n\u25cf Working again on ${all()[folder]}`);
      line = '';
    }
  });
}
