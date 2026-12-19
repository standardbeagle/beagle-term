#!/usr/bin/env node
// A stand-in `tman` for demo videos, so the window's Fleet views have a machine to show.
//
// start-demo-stack.mjs points the daemon at it (BEAGLE_TMAN) with a one-machine inventory
// (lib/demo-fleet.kdl, FLEET_MACHINES_FILE). Until a segment creates `enabled` in
// BEAGLE_FAKE_TMAN_DIR it answers like a host with no tman (exit 127), so every other demo sees
// exactly what it saw before: no fleet, and no agent gate. Once enabled it reports two queues with
// believable, demo-only work, and admits every `tman hold` at once (an agent never waits on camera).
// The shapes are the ones the daemon reads (tman docs/json.md, schema 1; TmanJson.cs), as in the
// E2E fake (tests/playwright/fixtures/fake-tman), which this one simplifies.
import fs from 'node:fs';
import path from 'node:path';

const dir = process.env.BEAGLE_FAKE_TMAN_DIR;
const args = process.argv.slice(2);
if (!dir || !fs.existsSync(path.join(dir, 'enabled'))) {
  process.stderr.write('tman: command not found\n');
  process.exit(127);
}
const holdsDir = path.join(dir, 'holds');
fs.mkdirSync(holdsDir, {recursive: true});
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; } };
const iso = (msAgo) => new Date(Date.now() - msAgo).toISOString();

function holds() {
  const list = [];
  for (const f of fs.readdirSync(holdsDir)) {
    try {
      const h = JSON.parse(fs.readFileSync(path.join(holdsDir, f), 'utf8'));
      if (alive(h.pid)) list.push(h); else fs.rmSync(path.join(holdsDir, f), {force: true});
    } catch { /* being written */ }
  }
  return list;
}

function report() {
  const agents = [
    {id: 'h-review', state: 'admitted', hold: true, slots: 1, labels: {kind: 'agent', agent: 'review'}, queuedAt: iso(2_400_000), admittedAt: iso(2_400_000)},
    ...holds().map((h) => ({id: h.id, state: 'admitted', hold: true, slots: 1, labels: h.labels, queuedAt: h.queuedAt, admittedAt: h.queuedAt})),
  ];
  const runs = [
    {id: 'r-build', state: 'running', command: 'dotnet build', cores: 2, memMb: 2048, labels: {kind: 'build', agent: 'api'}, queuedAt: iso(90_000), admittedAt: iso(90_000)},
    {id: 'r-test', state: 'running', command: 'pnpm vitest run', cores: 2, memMb: 1536, labels: {kind: 'test', agent: 'docs'}, queuedAt: iso(40_000), admittedAt: iso(40_000)},
  ];
  const waiting = [{id: 'r-e2e', state: 'queued', command: 'pnpm e2e', cores: 4, memMb: 4096, position: 1, labels: {kind: 'e2e', agent: 'api'}, queuedAt: iso(20_000)}];
  return {
    schema: 1,
    host: {cores: 8, memMb: 16384, userReserve: {cores: 2, memMb: 4096}},
    queues: [
      {name: 'agents', budget: {cores: 8, memMb: 16384, slots: 4}, declaredBudget: {cores: 8, memMb: 16384, slots: 4},
        booked: {cores: 0, memMb: 0, slots: agents.length}, free: {cores: 6, memMb: 12288, slots: Math.max(0, 4 - agents.length)},
        unattributed: {cores: 0.5, memMb: 1024}, exclusiveHeld: false,
        admittedCount: agents.length, waitingCount: 0, admitted: agents, waiting: []},
      {name: 'default', budget: {cores: 6, memMb: 12288, slots: null}, declaredBudget: {cores: 8, memMb: 16384, slots: null},
        booked: {cores: 4, memMb: 3584, slots: 0}, free: {cores: 2, memMb: 8704, slots: null},
        unattributed: {cores: 0.5, memMb: 1024}, exclusiveHeld: false,
        admittedCount: runs.length, waitingCount: waiting.length, admitted: runs, waiting},
    ],
  };
}

const labelsOf = (argv) => {
  const labels = {};
  for (let i = 0; i < argv.length; i++) if (argv[i] === '--label' && argv[i + 1]) { const [k, ...v] = argv[++i].split('='); labels[k] = v.join('='); }
  return labels;
};

const [cmd, ...rest] = args;
switch (cmd) {
  case 'help':
    if (rest[0] === 'hold') { process.stdout.write('usage: tman hold --queue Q [--slots N] [--cores C] [--mem M] [--pid P] [--label k=v]\n'); process.exit(0); }
    process.exit(2);
    break;
  case 'queue': process.stdout.write(JSON.stringify(report()) + '\n'); process.exit(0); break;
  case 'ls': process.stdout.write(JSON.stringify({schema: 1, runs: [], holds: []}) + '\n'); process.exit(0); break;
  case 'hold': {
    const id = 'dh-' + Math.random().toString(16).slice(2, 10);
    const file = path.join(holdsDir, id + '.json');
    fs.writeFileSync(file, JSON.stringify({id, pid: process.pid, labels: labelsOf(rest), queuedAt: new Date().toISOString()}));
    const drop = () => { fs.rmSync(file, {force: true}); process.exit(0); };
    process.on('SIGTERM', drop);
    process.on('SIGINT', drop);
    process.stderr.write('tman: holding 1 slot in agents\n');
    setInterval(() => { if (!fs.existsSync(file)) process.exit(75); }, 1000);
    break;
  }
  case 'release':
  case 'kill': {
    const file = path.join(holdsDir, `${rest[0]}.json`);
    if (fs.existsSync(file)) {
      try { const h = JSON.parse(fs.readFileSync(file, 'utf8')); fs.rmSync(file, {force: true}); if (alive(h.pid)) process.kill(h.pid); } catch { /* raced */ }
    }
    process.exit(0);
    break;
  }
  default: process.exit(2);
}
