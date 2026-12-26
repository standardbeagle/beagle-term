#!/usr/bin/env node
// Every Playwright spec says on its first line where it runs:
//
//   // e2e: linux              platform-neutral, and the SSH and Docker specs (their fixtures are Linux containers):
//                              the Linux fleet runners, per change
//   // e2e: windows: <why>     WSL, ConPTY, the local Windows shell: the Windows E2E boxes only
//   // e2e: linux and windows: <why>
//                              runs on Linux, and takes another way on Windows (a .cmd program, bctl.exe): Linux per
//                              change, both in the nightly full suite
//
// The spec holds its own line so that two pull requests that each add a spec never edit the same file. The readers are
// scripts/e2e-platforms.ps1 (run-e2e.ps1, run-e2e-linux.ps1) and dev-setup's bt-e2e.
//
//   node tests/playwright/scripts/check-e2e-platforms.mjs [tests dir]     (Fast Checks; no install needed)
//
// Fails when a spec has no such line, the line is none of these, or a spec that runs on Linux drives WSL:
// a wsl:// URI or one of the WSL helpers cannot run on a Linux runner. It also fails when e2e-platforms.json, the list
// these lines replaced, is back: a branch from before the change brings it in by keeping its side of the merge
// conflict, and nothing reads it. Each message says what to do, because the reader may never have seen the change.
// The rest of a spec's tier is judgement (a win32 branch, the local shell), confirmed by running it on Linux.
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import { dirname, join, posix } from 'node:path';
import { fileURLToPath } from 'node:url';

const tests = process.argv[2] ?? join(dirname(fileURLToPath(import.meta.url)), '..', 'tests');
const specs = readdirSync(tests).filter((f) => f.endsWith('.spec.ts')).sort();
const WSL = /wsl:\/\/|wslCommand|getDefaultWslDistro|checkWslFixture|checkWslSessionServer|BEAGLE_E2E_WSL_DISTRO|wsl\.exe|destructiveWslAllowed/;
const FORMS = '"// e2e: linux" (runs on the Linux runners), "// e2e: windows: <why>" (WSL, ConPTY, the local Windows shell) or "// e2e: linux and windows: <why>" (runs on Linux, with a win32 branch)';
const problems = [];
let linux = 0;
let both = 0;

for (const spec of specs) {
  const [first, ...rest] = readFileSync(join(tests, spec), 'utf8').replace(/^\ufeff/, '').split(/\r?\n/);
  const value = first.match(/^\/\/ e2e: (.*)$/)?.[1].trim();
  if (value === undefined) {
    problems.push([spec, `line 1 does not say where it runs. Add a line 1: ${FORMS}.`]);
  } else if (value === 'linux' || /^linux and windows: \S/.test(value)) {
    if (value === 'linux') linux++; else both++;
    const drives = rest.join('\n').match(WSL);
    if (drives) problems.push([spec, `marked for Linux but drives WSL ("${drives[0]}"); a Linux runner has no WSL. Mark it "// e2e: windows: drives WSL".`]);
  } else if (!/^windows: \S/.test(value)) {
    problems.push([spec, `"${value}" is none of the forms. Make the first line ${FORMS}.`]);
  }
}

if (specs.length === 0) problems.push(['tests', `no spec files in ${tests}`]);
const OLD = '../e2e-platforms.json';
if (existsSync(join(tests, OLD))) {
  problems.push([OLD, 'this list is gone; each spec says where it runs on its own line 1. Delete the file (git rm tests/playwright/e2e-platforms.json) and move the value of each spec you added to its line 1, as "// e2e: <value>".']);
}
if (problems.length) {
  // `::error::` is a GitHub Actions annotation: it shows on the pull request, on the file.
  if (process.env.GITHUB_ACTIONS === 'true') for (const [f, p] of problems) console.log(`::error file=${posix.join('tests/playwright/tests', f)},line=1::${p}`);
  console.error(`e2e platforms: ${problems.length} problem(s)\n${problems.map(([f, p]) => `  ${f}: ${p}`).join('\n')}`);
  process.exit(1);
}
console.log(`e2e platforms: ${specs.length} specs, ${linux} linux, ${specs.length - linux - both} windows, ${both} both`);
