#!/usr/bin/env node
/**
 * `ai-usage pace --json` for claude-accounts.spec.ts: the spec's usage.json, or nothing (so no other spec sees an account).
 * `pace --agent` knows no accounts, also while that file is there, so agents start as they are. The daemon keeps its answer for a
 * minute: one it cannot read holds back every agent and thread of claude in the specs that come next.
 */
import fs from 'node:fs';
import path from 'node:path';
if (process.argv.includes('--agent')) process.stdout.write('{"accounts":[]}');
else try { process.stdout.write(fs.readFileSync(path.join(process.env.BEAGLE_FAKE_CLAUDE_DIR, 'usage.json'), 'utf8')); } catch { process.exit(3); }
