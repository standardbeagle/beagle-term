#!/usr/bin/env node
// Keeps tests/playwright/e2e-platforms.json honest about where each spec runs.
//
//   node tests/playwright/scripts/check-e2e-platforms.mjs        (Fast Checks; no install needed)
//
// Fails when:
//   * a value is not "linux" or "windows: <why>" (a Windows-only spec says why);
//   * a "linux" spec drives WSL: a wsl:// URI or one of the WSL helpers cannot run on a Linux runner.
// Warns, and passes, when:
//   * a spec file has no entry. It runs on Windows, which runs every spec (Get-E2eTier in
//     scripts/e2e-platforms.ps1, and bt-e2e); listing it "linux" is what moves it to the Linux runners.
//   * an entry names a spec file that does not exist. Nothing reads an entry without its spec.
// These two were failures, and each broke main after a merge rather than the pull request that caused
// it: a PR whose checks ran before another PR added or removed a spec (or before this check existed)
// was green against its old base and red once both were on main (#309, #320). Neither is wrong
// enough to stop a merge for, so neither can turn main red.
// The rest of a spec's tier is judgement (a win32 branch, the local shell), confirmed by running it on
// Linux, so the check stops at what is certain.
import { readFileSync, readdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const manifestPath = join(root, 'e2e-platforms.json');
const specs = readdirSync(join(root, 'tests')).filter((f) => f.endsWith('.spec.ts')).sort();
const manifest = JSON.parse(readFileSync(manifestPath, 'utf8')).specs ?? {};
const WSL = /wsl:\/\/|wslCommand|getDefaultWslDistro|checkWslFixture|checkWslSessionServer|BEAGLE_E2E_WSL_DISTRO|wsl\.exe|destructiveWslAllowed/;
const problems = [];
const warnings = [];

for (const spec of specs) {
  const value = manifest[spec];
  if (value === undefined) {
    warnings.push(`${spec}: no entry, so it runs on Windows only. Add "${spec}": "linux" (runs on the Linux runners) or "windows: <why>" (WSL, ConPTY, a win32 branch, the local Windows shell).`);
    continue;
  }
  if (typeof value !== 'string' || !/^(linux|windows: \S.*)$/.test(value)) {
    problems.push(`${spec}: "${value}" is not "linux" or "windows: <why>".`);
    continue;
  }
  if (value === 'linux') {
    const m = readFileSync(join(root, 'tests', spec), 'utf8').match(WSL);
    if (m) problems.push(`${spec}: marked linux but drives WSL ("${m[0]}"); a Linux runner has no WSL. Mark it "windows: drives WSL".`);
  }
}
for (const spec of Object.keys(manifest)) {
  if (!specs.includes(spec)) warnings.push(`${spec}: in e2e-platforms.json but there is no tests/${spec}. Remove or rename the entry.`);
}

// `::warning::` is a GitHub Actions annotation: it shows on the pull request's checks; elsewhere it is a plain line.
const annotate = process.env.GITHUB_ACTIONS === 'true';
for (const w of warnings) console.log(annotate ? `::warning file=tests/playwright/e2e-platforms.json::${w}` : `warning: ${w}`);
if (problems.length) {
  console.error(`e2e-platforms.json: ${problems.length} problem(s)\n  ${problems.join('\n  ')}`);
  process.exit(1);
}
const linux = specs.filter((s) => manifest[s] === 'linux').length;
const unlisted = specs.filter((s) => manifest[s] === undefined).length;
console.log(`e2e-platforms.json: ${specs.length} specs, ${linux} linux, ${specs.length - linux} windows${unlisted ? ` (${unlisted} unlisted)` : ''}`);
