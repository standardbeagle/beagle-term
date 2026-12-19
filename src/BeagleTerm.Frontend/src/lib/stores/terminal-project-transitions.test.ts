/**
 * Where a terminal works — its project — walked through every transition it goes through, asserting what each
 * surface reads after each step: the daemon's place (`placeOf`, the Projects lens reads it), the terminal's own block
 * header (`terminalPlaceOf`) and the project name a row falls back to (`daemonProjectName`). A transition table in the statewalk
 * style: the daemon recomputes the place from where the terminal IS on every read, so the page must never keep a
 * value an event after it has replaced.
 *
 * The events, as the page sees them:
 *   spawn      — a listing row on connect (`process:listActivity`, for a process the page has not heard of)
 *   push       — `process:activity` from the daemon's publisher: a project when it is in one, else a folder label
 *   cd / child — a push whose place moved (the foreground program's directory, `/proc/<pid>/cwd`)
 *   reconnect  — `sm:connected` again: a listing for processes the page already knows
 *   handover   — a live upgrade hands the sessions to a new daemon under the same ids: `sm:connected`, a listing
 *   reload     — a fresh page: nothing held, a listing
 */
import { describe, it, expect, vi } from 'vitest';

vi.mock('./messages', () => ({
  on: vi.fn(() => () => {}),
  send: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  getConnectionStatus: vi.fn(() => 'connected')
}));
const tryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...args: unknown[]) => tryRequest(...args), request: vi.fn() }));

const { processActivity } = await import('./process-activity.svelte');
const { daemonProjectName, terminalPlaceOf } = await import('./process-identity');

const ID = 'dp-agent';
type Place = { project?: { key: string; name: string; branch?: string | null }; folder?: string };
const inRepo = (name: string, branch = 'main'): Place => ({ project: { key: `origin:example.com/acme/${name}`, name, branch } });
const inFolder = (folder: string): Place => ({ folder });

/** A listing row as the daemon writes it: nulls are left off the wire. */
const row = (place: Place) => ({ processId: ID, sessionManagerId: 'sm1', state: 'working', agent: 'claude', ...place });

async function listing(place: Place) {
  tryRequest.mockResolvedValueOnce({ ok: true, value: { processes: [row(place)] } });
  // What `sm:connected` runs: the host's listing.
  await processActivity.seed('sm1');
}

type Step = { event: string; run: () => void | Promise<void>; project: string | null; branch?: string | null; folder?: string | null };

const table: Step[] = [
  { event: 'spawn (listing on connect)', run: () => listing(inRepo('tool')), project: 'tool', branch: 'main' },
  { event: 'push, nothing moved', run: () => processActivity.apply(row(inRepo('tool'))), project: 'tool', branch: 'main' },
  { event: 'cd out of any repository (push with a folder)', run: () => processActivity.apply(row(inFolder('tmp/scratch'))), project: null, folder: 'tmp/scratch' },
  { event: 'cd into another repository', run: () => processActivity.apply(row(inRepo('docs'))), project: 'docs', branch: 'main' },
  { event: 'foreground child works in a third repository, on a branch', run: () => processActivity.apply(row(inRepo('api', 'fix/login'))), project: 'api', branch: 'fix/login' },
  { event: 'reconnect: a listing for a process the page knows', run: () => listing(inRepo('tool', 'fix/deploy')), project: 'tool', branch: 'fix/deploy' },
  { event: 'live upgrade handover: the new daemon lists it in a folder', run: () => listing(inFolder('client/site')), project: null, folder: 'client/site' },
  { event: 'handover, then the new daemon lists it in a repository', run: () => listing(inRepo('tool', 'main')), project: 'tool', branch: 'main' },
  { event: 'reload: a fresh page, a listing', run: async () => { processActivity.reset(); await listing(inRepo('docs', 'next')); }, project: 'docs', branch: 'next' }
];

describe('a terminal\'s project after each transition (transition table)', () => {
  it('every surface reads the place the latest event gave, never one an event replaced', async () => {
    processActivity.reset();
    for (const step of table) {
      await step.run();
      const place = processActivity.placeOf(ID);
      const got = {
        event: step.event,
        project: place?.project?.name ?? null,
        branch: place?.project ? place.project.branch : undefined,
        folder: place?.folder ?? null,
        rowName: daemonProjectName(ID),
        // The terminal's own block header (terminalPlaceOf); the shell pane around it never takes this.
        blockHeader: { project: terminalPlaceOf(ID).project, branch: terminalPlaceOf(ID).branch }
      };
      expect.soft(got).toEqual({
        event: step.event,
        project: step.project,
        branch: step.project ? step.branch ?? null : undefined,
        folder: step.project ? null : step.folder ?? null,
        rowName: step.project,
        blockHeader: { project: step.project, branch: step.project ? step.branch ?? null : null }
      });
    }
  });
});
