import { describe, it, expect, beforeEach, vi } from 'vitest';
import { createRunCommand, type RunPlace } from './run-command.svelte';
import { recentCommands } from './recent-commands.svelte';
import { updateHolds } from './update-holds';

const web: RunPlace = { id: 'local|web', key: 'repo:/w/web', name: 'web', hostKey: 'local', via: null, label: 'web' };
const api: RunPlace = { id: 'host:b|api', key: 'repo:/w/api', name: 'api', hostKey: 'b', via: 'host:b', label: 'api · b' };

/** A computer that answers when told to. */
function rig() {
  let opened: string | null = null;
  const answers: Array<(r: { processId: string } | { refused: string }) => void> = [];
  const start = vi.fn(() => new Promise<{ processId: string } | { refused: string }>((r) => answers.push(r)));
  const ended = new Set<string>();
  const run = createRunCommand({ start, where: () => opened ?? '', open: (id) => !ended.has(id) && ((opened = id), true) });
  return { ended, run, start, answers, opened: () => opened, userOpens: (id: string | null) => (opened = id) };
}

describe('Run a command: the run', () => {
  beforeEach(() => {
    globalThis.localStorage?.clear?.();
    recentCommands.clear();
  });

  it('one at a time: a second Run while the terminal starts, from whichever box, is not a second command', async () => {
    const r = rig();
    r.run.line = 'git push';
    const first = r.run.go(web);
    expect(r.run.starting).toBe(true);
    expect(r.run.line, 'a box opened now shows what is starting').toBe('git push');
    expect(await r.run.go(api)).toBe(false);
    expect(r.start).toHaveBeenCalledTimes(1);
    r.answers[0]({ processId: 'p-1' });
    expect(await first).toBe(true);
    expect(r.opened()).toBe('p-1');
    expect(r.run.takeLine('p-1')).toBe('git push');
    expect(r.run.takeLine('p-1')).toBeNull();
  });

  it('a refusal that comes when its box is closed is there when one is opened again, with the line', async () => {
    const r = rig();
    r.run.line = ' export TOKEN=x ';
    const done = r.run.go(web);
    r.answers[0]({ refused: 'That project has no folder on this host' });
    expect(await done).toBe(false);
    expect(r.run.problem).toMatchObject({ text: 'That project has no folder on this host. The command has not run.', place: web });
    expect(r.run.line).toBe(' export TOKEN=x ');
    expect(r.run.busy).toBe(true);
    expect(recentCommands.list).toEqual([]);
  });

  it('does not take the user out of a terminal opened meanwhile, and keeps each terminal its own line', async () => {
    const r = rig();
    r.run.line = 'make';
    const first = r.run.go(web);
    r.userOpens('p-mine');
    r.answers[0]({ processId: 'p-1' });
    expect(await first).toBe(false);
    expect(r.opened()).toBe('p-mine');
    expect(r.run.ready).toEqual({ processId: 'p-1', place: web });

    r.userOpens(null);
    r.run.line = 'ls';
    expect(await r.run.go(api), 'a second run would hide the one that waits').toBe(false);
    expect(r.start).toHaveBeenCalledTimes(1);
    expect(r.run.openReady()).toBe(true);
    expect(r.opened()).toBe('p-1');
    expect(r.run.takeLine('p-1')).toBe('make');
    expect(r.run.ready).toBeNull();
  });

  it('stays in the project it was chosen for, however the list changes', () => {
    const r = rig();
    r.run.choose([web, api]);
    expect(r.run.place?.id).toBe(web.id);
    r.run.choose([api, web]);
    expect(r.run.place?.id, 'the list was sorted anew').toBe(web.id);
    r.run.line = 'rm -rf build';
    r.run.choose([api]);
    expect(r.run.place?.id, 'its computer went away').toBe(web.id);
  });

  it('a terminal closed before its prompt gives the line back, unless another was written', () => {
    const r = rig();
    r.run.giveBack('make');
    expect(r.run.line).toBe('make');
    expect(r.run.problem?.text).toBe('This command has not run.');
    expect(r.run.returned).toBe(1);
    r.run.giveBack('ls');
    expect(r.run.line).toBe('make');
    expect(r.run.problem?.text).toBe('“ls” has not run.');
  });

  async function waiting() {
    const r = rig();
    r.run.line = 'make';
    const done = r.run.go(web);
    r.userOpens('p-mine');
    r.answers[0]({ processId: 'p-1' });
    await done;
    return r;
  }

  it('a terminal that ended before it was opened gives the line back and says so', async () => {
    const r = await waiting();
    r.ended.add('p-1');
    expect(r.run.openReady()).toBe(false);
    expect(r.opened()).toBe('p-mine');
    expect(r.run.line).toBe('make');
    expect(r.run.problem).toMatchObject({ text: 'That terminal is not there any more. The command has not run.', place: web });
    expect(r.run.takeLine('p-1')).toBeNull();
  });

  it('a waiting run can be called off: its terminal opened later gets nothing', async () => {
    const r = await waiting();
    r.run.dropReady();
    expect(r.run.ready).toBeNull();
    expect(r.run.line).toBe('make');
    expect(r.run.takeLine('p-1')).toBeNull();
  });

  it('no update reloads the page while it holds a command', async () => {
    const r = rig();
    const others = updateHolds(); // the page's count: earlier tests left commands in their boxes
    const held = () => updateHolds() - others;
    expect(held()).toBe(0);
    r.run.line = 'make';
    expect(held()).toBe(1);
    const done = r.run.go(web);
    r.userOpens('p-mine');
    r.answers[0]({ processId: 'p-1' });
    await done;
    expect(held(), 'it waits to be opened').toBe(1);
    r.run.openReady();
    r.run.takeLine('p-1');
    expect(held()).toBe(0);
  });
});
