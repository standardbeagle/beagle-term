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
//                   "agentsSlots": N = the `agents` queue's slot budget (default 1). The spec raises
//                   it mid-wait, as a user editing tman's config does.
//                   "admitDelayMs": M = an admission that fits lands M ms after it first fits, so the
//                   strip's words about it can be seen.
//                   "queueControls": true = tman 0.24's queue controls: the `default` queue reports `measured`
//                   (trust mode "observe") and two waiters with priorities — `q-false` (project proj-a, fits by
//                   measure: `measuredSince`) and `q-short` (proj-a, more memory than is free) — and `start-now` /
//                   `prio` answer `{"changed":[…]}` (exit 3 when nothing matched) and append each call to
//                   commands.log, one JSON line {cmd, args}, so the queue-controls spec sees what was sent.
//   holds/<id>.json one per `tman hold` this fake is serving (removed by release/kill, and ignored
//                   once its process is gone: the daemon ends an old-style hold by killing it).
//   holds.log       one JSON line per thing that happened to a hold: {event: hold|admitted|ended,
//                   id, bthold, budget?} — how the spec sees that a hold was re-taken (a second
//                   booking under the same bthold base, `<id>.1`, after the first one ended).
//
// It behaves as tman up to 0.8.1 does: a waiting `tman hold` judges itself against the slot budget it
// read when it STARTED, so raising `agentsSlots` admits no booking that was already waiting — only a
// new one (which is what the daemon's re-take makes). Admission is in arrival order: a hold is
// admitted when the admitted bookings, everyone ahead of it in line (h-ahead, which never moves, and
// earlier holds), and itself fit in its budget. An admitted hold says so the way an old tman does
// ("tman: holding …" on stderr) and lives until it is killed.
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

const logFile = path.join(dir, 'holds.log');
function log(entry) {
  try { fs.appendFileSync(logFile, JSON.stringify({ at: new Date().toISOString(), ...entry }) + '\n'); } catch { /* best effort */ }
}

const budgetNow = () => (typeof scenario.agentsSlots === 'number' && scenario.agentsSlots > 0 ? scenario.agentsSlots : 1);

function liveHolds() {
  const list = [];
  for (const f of fs.readdirSync(holdsDir)) {
    if (!f.endsWith('.json')) continue;
    try {
      const h = JSON.parse(fs.readFileSync(path.join(holdsDir, f), 'utf8'));
      if (alive(h.pid)) list.push(h);
      else {
        fs.rmSync(path.join(holdsDir, f), { force: true });
        log({ event: 'ended', id: h.id, bthold: h.labels?.bthold, by: 'gone' });
      }
    } catch { /* a file being written */ }
  }
  return list.sort((a, b) => a.queuedAt.localeCompare(b.queuedAt) || a.id.localeCompare(b.id));
}

const iso = (msAgo) => new Date(Date.now() - msAgo).toISOString();

function report() {
  const busy = { id: 'h-busy', state: 'admitted', hold: true, slots: 1, labels: { kind: 'agent', agent: 'e2e-busy' }, queuedAt: iso(3_600_000), admittedAt: iso(3_599_000) };
  const ahead = { id: 'h-ahead', state: 'queued', hold: true, slots: 1, position: 1, labels: { kind: 'agent', agent: 'e2e-ahead' }, queuedAt: iso(600_000) };
  const build = { id: 'r-build', state: 'running', command: 'node build.js --token=NEVER-SHOWN', cores: 2, memMb: 2048, labels: { kind: 'build', agent: 'e2e-fake' }, queuedAt: iso(120_000), admittedAt: iso(120_000) };
  const holds = liveHolds();
  const aheadLive = !ended.has(ahead.id);
  const waiting = [ahead, ...holds.filter((h) => !h.admitted).map((h, i) => ({ id: h.id, state: 'queued', hold: true, slots: 1, position: (aheadLive ? 2 : 1) + i, labels: h.labels, queuedAt: h.queuedAt }))]
    .filter((e) => !ended.has(e.id));
  const admittedAgents = [busy, ...holds.filter((h) => h.admitted).map((h) => ({ id: h.id, state: 'admitted', hold: true, slots: 1, labels: h.labels, queuedAt: h.queuedAt, admittedAt: h.admittedAt }))]
    .filter((e) => !ended.has(e.id));
  const budget = budgetNow();
  const admittedDefault = [build].filter((e) => !ended.has(e.id));
  const waitingDefault = scenario.queueControls ? queueWaiters() : [];
  return {
    schema: 1,
    host: { cores: 8, memMb: 16384, userReserve: { cores: 2, memMb: 4096 } },
    queues: [
      {
        name: 'agents', budget: { cores: 8, memMb: 16384, slots: budget }, declaredBudget: { cores: 8, memMb: 16384, slots: budget },
        booked: { cores: 0, memMb: 0, slots: admittedAgents.length }, free: { cores: 6, memMb: 12288, slots: Math.max(0, budget - admittedAgents.length) },
        unattributed: { cores: 0.5, memMb: 1024 }, exclusiveHeld: false,
        admittedCount: admittedAgents.length, waitingCount: waiting.length, admitted: admittedAgents, waiting
      },
      {
        name: 'default', budget: { cores: 6, memMb: 12288, slots: null }, declaredBudget: { cores: 8, memMb: 16384, slots: null },
        booked: { cores: 2 * admittedDefault.length, memMb: 2048 * admittedDefault.length, slots: 0 },
        free: { cores: 6 - 2 * admittedDefault.length, memMb: 12288 - 2048 * admittedDefault.length, slots: null },
        unattributed: { cores: 0.5, memMb: 1024 }, exclusiveHeld: false,
        admittedCount: admittedDefault.length, waitingCount: waitingDefault.length, admitted: admittedDefault, waiting: waitingDefault,
        ...(scenario.queueControls ? {
          probe: { cores: 1, memMb: 1024, slots: 0, admitsNow: false, bookedAdmitsNow: false, measuredAdmitsNow: true },
          measured: { mode: 'observe', freeCores: 4, freeMemMb: 9000, inUseMb: 5000, busyCores: 2, toComeMb: 0, toComeCores: 0, marginMb: 1600, margin: 0.1, closed: null }
        } : {})
      }
    ]
  };
}

// tman 0.24's waiters for the queue-controls spec; their priority and start-now come from queue-state.json.
// q-false's prediction names the 12 earlier runs it comes from: the daemon shows none that rests on fewer than three.
const queueStateFile = path.join(dir, 'queue-state.json');
function queueState() {
  try { return JSON.parse(fs.readFileSync(queueStateFile, 'utf8')); } catch { return { 'q-false': { priority: 0 }, 'q-short': { priority: 0 } }; }
}
function queueWaiters() {
  const st = queueState();
  const base = (id, over) => ({
    id, state: 'queued', hold: false, position: 1, queuedAt: iso(15 * 60_000), waitedSeconds: 900,
    priority: st[id]?.priority ?? 0, startNowAt: st[id]?.startNowAt ?? null, startNowBy: st[id]?.startNowAt ? 'user' : null,
    waitingOn: null, predicted: null, predictedStartAt: null, predictedWallSeconds: null, measuredSince: null, ...over
  });
  return [
    base('q-false', { command: 'cargo build', name: 'cargo-build', cores: 6, memMb: 2048, position: 1,
      measuredSince: iso(10 * 60_000), predicted: { memMb: 1500, cores: 1.5, wallSeconds: 420, runs: 12 }, predictedWallSeconds: 420,
      labels: { kind: 'build', repo: 'proj-a' } }),
    base('q-short', { command: 'make', name: 'make-all', cores: 1, memMb: 30000, position: 2, queuedAt: iso(12 * 60_000),
      waitingOn: st['q-short']?.startNowAt ? 'memory pressure' : null, labels: { kind: 'build', repo: 'proj-a' } })
  ];
}
function logCommand(cmd, argv) {
  try { fs.appendFileSync(path.join(dir, 'commands.log'), JSON.stringify({ at: new Date().toISOString(), cmd, args: argv }) + '\n'); } catch { /* best effort */ }
}
function saveQueueState(st) { fs.writeFileSync(queueStateFile, JSON.stringify(st)); }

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
    const labels = labelsOf(rest);
    // The budget this waiter judges itself by, read ONCE: tman up to 0.8.1.
    const myBudget = budgetNow();
    // Bookings whose process is gone are reaped first, so the log says they ended before this began.
    try { liveHolds(); } catch { /* best effort */ }
    const record = { id, pid: process.pid, labels, queuedAt: new Date().toISOString(), admitted: false };
    fs.writeFileSync(file, JSON.stringify(record));
    log({ event: 'hold', id, bthold: labels.bthold, budget: myBudget });
    const drop = () => {
      try { fs.rmSync(file, { force: true }); } catch { /* gone */ }
      log({ event: 'ended', id, bthold: labels.bthold, by: 'signal' });
      process.exit(0);
    };
    process.on('SIGTERM', drop);
    process.on('SIGINT', drop);
    let fitsSince = 0;
    setInterval(() => {
      if (!fs.existsSync(file)) process.exit(75);
      if (record.admitted) return;
      let others;
      try { others = liveHolds().filter((h) => h.id !== id); } catch { return; }
      const freshEnded = new Set((() => { try { return JSON.parse(fs.readFileSync(endedFile, 'utf8')); } catch { return []; } })());
      const admitted = (freshEnded.has('h-busy') ? 0 : 1) + others.filter((h) => h.admitted).length;
      const ahead = (freshEnded.has('h-ahead') ? 0 : 1)
        + others.filter((h) => !h.admitted && (h.queuedAt < record.queuedAt || (h.queuedAt === record.queuedAt && h.id < id))).length;
      if (admitted + ahead + 1 > myBudget) { fitsSince = 0; return; }
      const delay = typeof scenario.admitDelayMs === 'number' ? scenario.admitDelayMs : 0;
      fitsSince ||= Date.now();
      if (Date.now() - fitsSince < delay) return;
      record.admitted = true;
      record.admittedAt = new Date().toISOString();
      fs.writeFileSync(file, JSON.stringify(record));
      log({ event: 'admitted', id, bthold: labels.bthold });
      process.stderr.write(`tman: holding 1 slot in agents\n`);
    }, 500);
    break;
  }
  case 'start-now':
  case 'prio': {
    logCommand(cmd, rest);
    if (!scenario.queueControls) { process.stderr.write(`tman: unknown command "${cmd}"\n`); process.exit(2); }
    const st = queueState();
    const ids = Object.keys(st);
    const label = rest.indexOf('--label') >= 0 ? rest[rest.indexOf('--label') + 1] : null;
    const words = rest.filter((a, i) => !a.startsWith('--') && rest[i - 1] !== '--label' && rest[i - 1] !== '--reason');
    const matched = label ? (label === 'repo=proj-a' ? ids : []) : ids.filter((id) => id === words[0]);
    if (matched.length === 0) { process.stdout.write(JSON.stringify({ changed: [] }) + '\n'); process.exit(3); }
    const now = new Date().toISOString();
    for (const id of matched) {
      if (cmd === 'start-now') st[id] = { ...st[id], startNowAt: now };
      else st[id] = { ...st[id], priority: Number(words[words.length - 1]) };
    }
    saveQueueState(st);
    process.stdout.write(JSON.stringify({ changed: matched.map((id) => ({ id, name: id, queue: 'default', priority: st[id].priority ?? 0, startNowAt: st[id].startNowAt ?? null })) }) + '\n');
    process.exit(0);
    break;
  }
  case 'release':
  case 'kill': {
    const id = rest[0];
    const file = path.join(holdsDir, `${id}.json`);
    if (fs.existsSync(file)) {
      try {
        const h = JSON.parse(fs.readFileSync(file, 'utf8'));
        fs.rmSync(file, { force: true });
        log({ event: 'ended', id: h.id, bthold: h.labels?.bthold, by: cmd });
        if (alive(h.pid)) process.kill(h.pid);
      } catch { /* raced */ }
      process.exit(0);
    }
    if (['h-busy', 'h-ahead', 'r-build'].includes(id)) {
      ended.add(id);
      fs.writeFileSync(endedFile, JSON.stringify([...ended]));
      process.exit(0);
    }
    // as tman does: release of an ended hold exits 1; kill of a run that is not live says so and exits 3
    if (cmd === 'kill') {
      process.stdout.write('no matching live runs\n');
      process.exit(3);
    }
    process.stderr.write(`tman: no live hold '${id}'\n`);
    process.exit(1);
    break;
  }
  default:
    process.stderr.write(`tman: unknown command "${cmd ?? ''}"\n`);
    process.exit(2);
}
