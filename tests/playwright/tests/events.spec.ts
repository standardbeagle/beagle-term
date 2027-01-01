// e2e: linux and windows: runs bctl.exe there
import { execFileSync, spawnSync } from 'child_process';
import { mkdtempSync } from 'fs';
import { tmpdir } from 'os';
import { join, resolve } from 'path';
import { test, expect } from '../fixtures/shared';
import { isWindows } from '../fixtures';
import { E2E_INSTANCE } from '../fixtures/remote-layout';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * `bctl events` and `bctl tag` against a real daemon (docs/features/events.md).
 *
 * As in bctl-operations.spec.ts, the CLI is built from source and run against the E2E instance's
 * own local daemon; the page exists only to bring that daemon up. Nothing here races a subscription:
 * a watch resumes from an id read back first (`--since`), which is the resume contract under test.
 */

const instance = E2E_INSTANCE;
const cliDir = resolve(__dirname, '../../../tools/bctl');
let bctl = '';

function run(args: string[], timeoutMs = 90_000) {
  // Not this shell's terminal identity: this test is not a process of the e2e daemon.
  const { BEAGLE_PROCESS_TOKEN: _t, BEAGLE_PROCESS_ID: _p, ...env } = process.env;
  const r = spawnSync(bctl, args, {
    encoding: 'utf8',
    timeout: timeoutMs,
    env: { ...env, BEAGLETERM_INSTANCE: instance, UID: process.env.BEAGLE_E2E_UID ?? 'beagle-e2e' },
  });
  return { status: r.status, out: r.stdout ?? '', err: r.stderr ?? '' };
}

const jsonLines = (out: string) => out.trim().split('\n').filter(Boolean).map((l) => JSON.parse(l));

test.describe.configure({ mode: 'serial' });

test.describe('bctl events: local daemon', () => {
  test.beforeAll(async ({ localPage }) => {
    void localPage; // the fixture brings the e2e instance's local daemon up
    const dir = mkdtempSync(join(e2eTmpdir(), 'bctl-events-e2e-'));
    bctl = join(dir, isWindows ? 'bctl.exe' : 'bctl');
    execFileSync('go', ['build', '-o', bctl, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
  });

  test('a tagged command is seen starting and exiting, by its tag, resuming from an id', async () => {
    const tag = `e2e:${Date.now().toString(36)}`;
    const started = run(['op', 'start', '--tag', tag, '--', 'pwsh', '-NoProfile', '-Command', 'Start-Sleep 120']);
    expect(started.status, started.err).toBe(0);
    const { operationId, processId } = JSON.parse(started.out);

    // Its start, found by the tag it was spawned with.
    const q = run(['events', 'query', '--since', '5m', '--select', `tag:${tag}`, '--type', 'process.started', '--json']);
    expect(q.status, q.err).toBe(0);
    const startedEvents = jsonLines(q.out) as { id: string; subject: { processId: string; tags: string[] } }[];
    expect(startedEvents).toHaveLength(1);
    expect(startedEvents[0].subject).toMatchObject({ processId, tags: [tag] });

    // A tag added while it runs.
    const tagged = run(['tag', processId, 'role:sleeper']);
    expect(tagged.status, tagged.err).toBe(0);
    expect(tagged.out.trim()).toBe(`${tag} role:sleeper`);

    const cancelled = run(['op', 'cancel', operationId]);
    expect(cancelled.status, cancelled.err).toBe(0);

    // The exit, by tag, after the start's id: delivered whether it happened before or after we asked.
    const w = run(['events', 'watch', '--select', `tag:${tag}`, '--type', 'process.exited', '--since', startedEvents[0].id,
      '--count', '1', '--timeout', '60', '--json']);
    expect(w.status, w.err).toBe(0);
    const [exited] = jsonLines(w.out);
    expect(exited).toMatchObject({ v: 1, type: 'process.exited', subject: { processId } });
    expect(exited.subject.tags).toEqual(expect.arrayContaining([tag, 'role:sleeper']));
  });

  test('a custom event is raised and read back, and a watch with nothing to see times out', async () => {
    const name = `e2e.${Date.now().toString(36)}`;
    const emitted = run(['events', 'emit', name, '--payload', '{"ok":true}']);
    expect(emitted.status, emitted.err).toBe(0);
    const id = emitted.out.trim();
    expect(id).toMatch(/^e-[0-9a-f]{8}-\d+$/);

    const q = run(['events', 'query', '--since', '5m', '--type', 'custom', '--json']);
    const mine = (jsonLines(q.out) as { id: string; data: { name: string; payload: unknown } }[])
      .filter((e) => e.data.name === name);
    expect(mine).toEqual([expect.objectContaining({ id, data: { name, payload: { ok: true } } })]);

    // After the last id there is nothing of this name to come.
    const w = run(['events', 'watch', '--type', 'custom', '--select', 'process:none-such', '--since', id, '--timeout', '2']);
    expect(w.status).toBe(124);
  });
});
