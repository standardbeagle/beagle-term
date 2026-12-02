#!/usr/bin/env node
// A fake `tman` for the fleet-allocation E2E spec (tests/fleet-allocation.spec.ts).
//
// The E2E backend points the daemon at it with BEAGLE_TMAN (scripts/start-backend.ps1
// -FakeTman), so a win-e2e box needs neither tman's fleet-allocation branch nor its real queues.
// It speaks the shapes the daemon reads (tman docs/json.md, schema 1; see TmanJson.cs) and keeps
// its state in a directory, BEAGLE_FAKE_TMAN_DIR:
//
//   scenario.json   written by the spec. ABSENT = no tman here: every command answers like a
//                   shell that has none (exit 127), so every other spec sees a host with no tman
//                   and the agent gate fails open, exactly as on a machine without tman.
//                   {"agentsFull": true} = an `agents` queue with a slot budget of 1, held, and
//                   one booking already waiting: a new hold waits, 2nd in line, and is never admitted.
//   holds/<id>.json one per `tman hold` this fake is serving (removed by release/kill, and ignored
//                   once its process is gone: the daemon ends an old-style hold by killing it).
//
// It never admits a hold: what the spec checks is the wait and its Cancel.
import fs from 'node:fs';
import path from 'node:path';

const dir = process.env.BEAGLE_FAKE_TMAN_DIR;
const args = process.argv.slice(2);

function noTman() {
  process.stderr.write('tman: command not found\n');
  process.exit(127);
}

if (!dir) noTman();
const scenarioFile = path.join(dir, 'scenario.json');
let scenario = null;
try { scenario = JSON.parse(fs.readFileSync(scenarioFile, 'utf8')); } catch { scenario = null; }
if (!scenario) noTman();

const holdsDir = path.join(dir, 'holds');
fs.mkdirSync(holdsDir, { recursive: true });
const endedFile = path.join(dir, 'ended.json');
const ended = new Set((() => { try { return JSON.parse(fs.readFileSync(endedFile, 'utf8')); } catch { return []; } })());

function alive(pid) {
  if (!pid) return false;
  try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; }
}

function liveHolds() {
  const list = [];
  for (const f of fs.readdirSync(holdsDir)) {
    if (!f.endsWith('.json')) continue;
    try {
      const h = JSON.parse(fs.readFileSync(path.join(holdsDir, f), 'utf8'));
      if (alive(h.pid)) list.push(h);
      else fs.rmSync(path.join(holdsDir, f), { force: true });
    } catch { /* a file being written */ }
  }
  return list.sort((a, b) => a.queuedAt.localeCompare(b.queuedAt));
}

const iso = (msAgo) => new Date(Date.now() - msAgo).toISOString();

function report() {
  const busy = { id: 'h-busy', state: 'admitted', hold: true, slots: 1, labels: { kind: 'agent', agent: 'e2e-busy' }, queuedAt: iso(3_600_000), admittedAt: iso(3_599_000) };
  const ahead = { id: 'h-ahead', state: 'queued', hold: true, slots: 1, position: 1, labels: { kind: 'agent', agent: 'e2e-ahead' }, queuedAt: iso(600_000) };
  const build = { id: 'r-build', state: 'running', command: 'node build.js --token=NEVER-SHOWN', cores: 2, memMb: 2048, labels: { kind: 'build', agent: 'e2e-fake' }, queuedAt: iso(120_000), admittedAt: iso(120_000) };
  const waiting = [ahead, ...liveHolds().map((h, i) => ({ id: h.id, state: 'queued', hold: true, slots: 1, position: 2 + i, labels: h.labels, queuedAt: h.queuedAt }))]
    .filter((e) => !ended.has(e.id));
  const admittedAgents = [busy].filter((e) => !ended.has(e.id));
  const admittedDefault = [build].filter((e) => !ended.has(e.id));
  return {
    schema: 1,
    host: { cores: 8, memMb: 16384, userReserve: { cores: 2, memMb: 4096 } },
    queues: [
      {
        name: 'agents', budget: { cores: 8, memMb: 16384, slots: 1 }, declaredBudget: { cores: 8, memMb: 16384, slots: 1 },
        booked: { cores: 0, memMb: 0, slots: admittedAgents.length }, free: { cores: 6, memMb: 12288, slots: 1 - admittedAgents.length },
        unattributed: { cores: 0.5, memMb: 1024 }, exclusiveHeld: false,
        admittedCount: admittedAgents.length, waitingCount: waiting.length, admitted: admittedAgents, waiting
      },
      {
        name: 'default', budget: { cores: 6, memMb: 12288, slots: null }, declaredBudget: { cores: 8, memMb: 16384, slots: null },
        booked: { cores: 2 * admittedDefault.length, memMb: 2048 * admittedDefault.length, slots: 0 },
        free: { cores: 6 - 2 * admittedDefault.length, memMb: 12288 - 2048 * admittedDefault.length, slots: null },
        unattributed: { cores: 0.5, memMb: 1024 }, exclusiveHeld: false,
        admittedCount: admittedDefault.length, waitingCount: 0, admitted: admittedDefault, waiting: []
      }
    ]
  };
}

function labelsOf(argv) {
  const labels = {};
  for (let i = 0; i < argv.length; i++) {
    if (argv[i] === '--label' && argv[i + 1]) {
      const [k, ...v] = argv[i + 1].split('=');
      labels[k] = v.join('=');
      i++;
    }
  }
  return labels;
}

const [cmd, ...rest] = args;
switch (cmd) {
  case 'help':
    // No --json and no --wait: the daemon then supervises a long-running `tman hold` child and
    // learns the hold's place from the queue report (its bthold label).
    if (rest[0] === 'hold') { process.stdout.write('usage: tman hold --queue Q [--slots N] [--cores C] [--mem M] [--pid P] [--label k=v]\n'); process.exit(0); }
    process.stderr.write(`tman: unknown command "${rest[0] ?? ''}"\n`);
    process.exit(2);
    break;
  case 'queue':
    process.stdout.write(JSON.stringify(report()) + '\n');
    process.exit(0);
    break;
  case 'ls':
    process.stdout.write(JSON.stringify({ schema: 1, runs: [], holds: [] }) + '\n');
    process.exit(0);
    break;
  case 'hold': {
    const id = 'fh-' + Math.random().toString(16).slice(2, 10);
    const file = path.join(holdsDir, id + '.json');
    fs.writeFileSync(file, JSON.stringify({ id, pid: process.pid, labels: labelsOf(rest), queuedAt: new Date().toISOString() }));
    const drop = () => { try { fs.rmSync(file, { force: true }); } catch { /* gone */ } process.exit(0); };
    process.on('SIGTERM', drop);
    process.on('SIGINT', drop);
    // Waits for ever: never admitted (an admitted old-style hold prints "tman: holding").
    setInterval(() => { if (!fs.existsSync(file)) process.exit(75); }, 1000);
    break;
  }
  case 'release':
  case 'kill': {
    const id = rest[0];
    const file = path.join(holdsDir, `${id}.json`);
    if (fs.existsSync(file)) {
      try { const h = JSON.parse(fs.readFileSync(file, 'utf8')); fs.rmSync(file, { force: true }); if (alive(h.pid)) process.kill(h.pid); } catch { /* raced */ }
      process.exit(0);
    }
    if (['h-busy', 'h-ahead', 'r-build'].includes(id)) {
      ended.add(id);
      fs.writeFileSync(endedFile, JSON.stringify([...ended]));
      process.exit(0);
    }
    process.stderr.write(`tman: no run or hold ${id}\n`);
    process.exit(1);
    break;
  }
  default:
    process.stderr.write(`tman: unknown command "${cmd ?? ''}"\n`);
    process.exit(2);
}
