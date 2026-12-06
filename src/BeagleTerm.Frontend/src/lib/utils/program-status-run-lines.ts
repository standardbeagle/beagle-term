/**
 * Program-status results as Projects info lines (spec v11 §6.6): a `done` or `error` record (OSC 7501,
 * docs/features/program-status.md) that names its program with `app` — `cargo`, `dotnet`, `tman`, a deploy
 * script — is a finished run, shown under the project of the terminal it was reported in. Registered with
 * core's run-line sources from here; the store and the lens never name it.
 *
 * Only finished records: a working or blocked one is already on the terminal's own row and card, and a run
 * line's job is "what came of it". The record text is the program's own and untrusted — shown as text, and
 * each line says which terminal it came from, so a program cannot pass for a program in another terminal.
 */
import { desktopStore } from '$lib/stores/desktop.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { runLineSources, type RunLineContext, type RunLineSource } from '$lib/stores/run-line-sources.svelte';
import type { ProgramStatusRecord } from '$lib/terminal/program-status';
import { openNode } from './rail-open';
import type { RunLine, RunLineKind } from './project-runs';

export const PROGRAM_STATUS_RUN_SOURCE = 'program-status';

/** One terminal's records, with what places them: its host and directory, and where it is on screen. */
export interface StatusTerminal {
  /** The daemon's process id (the records' owner). */
  processId: string;
  desktopId: string;
  /** The desktop's own id for the process, which opening it brings forward. */
  desktopProcessId: string;
  /** The terminal's name as the window shows it. */
  name: string;
  hostKey: string | null;
  path: string | null;
  records: readonly ProgramStatusRecord[];
}

/** Which kind of run a record reads as, by its app, title and id: a test runner, a linter, else a build. */
export function runKindOf(r: ProgramStatusRecord): RunLineKind {
  const words = `${r.app ?? ''} ${r.title ?? ''} ${r.id ?? ''}`.toLowerCase();
  if (/\b(test|tests|spec|vitest|jest|pytest|xunit|nunit|mocha|playwright)\b/.test(words)) return 'test';
  if (/\b(lint|clippy|eslint|ruff|flake8|golangci-lint|svelte-check|stylelint)\b/.test(words)) return 'lint';
  return 'build';
}

/** A finished record with an app as a line, without its project; null for anything else. */
export function programStatusRunLine(t: StatusTerminal, r: ProgramStatusRecord): RunLine | null {
  if ((r.state !== 'done' && r.state !== 'error') || !r.app || !r.at) return null;
  const failed = r.state === 'error';
  const said = r.msg ?? (failed ? 'failed' : 'done');
  return {
    id: `${PROGRAM_STATUS_RUN_SOURCE}:${t.processId}:${r.id ?? ''}`,
    source: PROGRAM_STATUS_RUN_SOURCE,
    kind: runKindOf(r),
    name: r.title ?? r.app,
    state: failed ? 'failed' : 'passed',
    detail: `${said} · in ${t.name}`,
    startedAt: r.at,
    endedAt: r.at,
    openLabel: 'Open terminal',
    openHint: 'opens the terminal it ran in',
    opensWork: true,
    open: () => openNode({ to: 'process', desktopId: t.desktopId, processId: t.desktopProcessId })
  };
}

/** Every terminal's finished records as lines, placed by the terminal's own directory. Pure. */
export function programStatusRunLines(terminals: readonly StatusTerminal[], ctx: RunLineContext): RunLine[] {
  const out: RunLine[] = [];
  for (const t of terminals) {
    if (!t.path) continue;
    let key: string | null | undefined;
    let looked = false;
    for (const r of t.records) {
      const line = programStatusRunLine(t, r);
      if (!line) continue;
      if (!looked) { key = ctx.projectKeyOf(t.hostKey, t.path); looked = true; }
      if (key) out.push({ ...line, projectKey: key });
    }
  }
  return out;
}

/** The window's terminals that carry program-status records. */
function statusTerminals(): StatusTerminal[] {
  const out: StatusTerminal[] = [];
  for (const d of desktopStore.desktops) {
    for (const p of d.processes) {
      const processId = p.daemonProcessId ?? p.id;
      const records = processActivity.get(processId)?.programStatus;
      if (!records?.length) continue;
      const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
      out.push({
        processId,
        desktopId: d.id,
        desktopProcessId: p.id,
        name: p.name || p.command || 'terminal',
        hostKey: sm?.connectionKey ?? null,
        path: p.startCwd ?? p.source?.cwd ?? sm?.cwd ?? null,
        records
      });
    }
  }
  return out;
}

export const programStatusRunLineSource: RunLineSource = {
  id: PROGRAM_STATUS_RUN_SOURCE,
  lines: (ctx) => programStatusRunLines(statusTerminals(), ctx)
};

runLineSources.register(programStatusRunLineSource);
