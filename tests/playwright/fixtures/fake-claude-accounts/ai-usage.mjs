#!/usr/bin/env node
/**
 * `ai-usage pace --json` for claude-accounts.spec.ts: the spec's usage.json. For every other spec this host has no account: asked where an
 * agent may start (`--agent`) it says so, as the real one does, for an answer that can't be read holds every agent back; else it says nothing.
 */
import fs from 'node:fs';
import path from 'node:path';
try { process.stdout.write(fs.readFileSync(path.join(process.env.BEAGLE_FAKE_CLAUDE_DIR, 'usage.json'), 'utf8')); }
catch {
  if (process.argv.includes('--agent')) process.stdout.write('{"accounts":[]}');
  else process.exit(3);
}
