#!/usr/bin/env node
/**
 * `ai-usage pace --json` for claude-accounts.spec.ts: the spec's usage.json, or nothing (so no other spec sees an account).
 * Without that file `pace --agent` knows no accounts, so agents start as they are; no answer would hold back every one of claude.
 */
import fs from 'node:fs';
import path from 'node:path';
try { process.stdout.write(fs.readFileSync(path.join(process.env.BEAGLE_FAKE_CLAUDE_DIR, 'usage.json'), 'utf8')); } catch {
  if (!process.argv.includes('--agent')) process.exit(3);
  process.stdout.write('{"accounts":[]}');
}
