#!/usr/bin/env node
/** `ai-usage pace --json` for claude-accounts.spec.ts: the spec's usage.json, or nothing (so no other spec sees an account). */
import fs from 'node:fs';
import path from 'node:path';
try { process.stdout.write(fs.readFileSync(path.join(process.env.BEAGLE_FAKE_CLAUDE_DIR, 'usage.json'), 'utf8')); } catch { process.exit(3); }
