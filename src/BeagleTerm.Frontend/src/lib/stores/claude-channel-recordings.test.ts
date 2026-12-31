/**
 * What the real Claude Code wrote and was told (tests/fixtures/claude-code-channel, recorded by scripts/record-claude-channel.mjs)
 * is a walk that the claude-code-* models allow. This says which step each record is; whether the model has that step there is the
 * model's to say. Every kind of record in a recording is in the list of the channel (docs/design/claude-code-channel/spec.md).
 */
import { readdirSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { modelText, startWalk, type Walk } from '../../test-setup/statewalk-walk';

type Message = Record<string, any>;
interface Line { version?: string; to?: Message; from?: Message; exit?: number | null; signal?: string }

const repo = resolve(process.cwd(), '../..');
const folder = resolve(repo, 'tests/fixtures/claude-code-channel');
const names = readdirSync(folder).map((f) => f.replace(/\.jsonl$/, '')).sort();
const recordings = Object.fromEntries(names.map((name): [string, Line[]] =>
  [name, readFileSync(resolve(folder, `${name}.jsonl`), 'utf8').trim().split('\n').map((line) => JSON.parse(line) as Line)]));

/** A record's kind, as spec.md names it. */
function kindOf({ to, from }: Line): string | null {
  const m = to ?? from;
  if (!m) return null;
  if (m.type === 'control_request') return `control_request/${m.request.subtype}`;
  if (m.type === 'stream_event') return `stream_event/${m.event.type}`;
  if (m.type === 'result' || m.type === 'system') return `${m.type}/${m.subtype}`;
  return m.type;
}

const blocks = (m: Message): Message[] => (Array.isArray(m.message?.content) ? m.message.content : []);
const results = (m: Message) => blocks(m).filter((b) => b.type === 'tool_result');
const isPrompt = ({ to }: Line) => to?.type === 'user';
const isRequest = (m: Message | undefined, subtype: string) => m?.type === 'control_request' && m.request.subtype === subtype;
/** The scrubbed notice keeps its words. */
const isNotice = (m: Message) => blocks(m).some((b) => b.type === 'text' && String(b.text).startsWith('[Request interrupted by user'));

/** The recording of each program, up to its exit. */
function programs(lines: Line[]): Line[][] {
  const all: Line[][] = [[]];
  for (const line of lines) {
    if (line.version) continue;
    all.at(-1)!.push(line);
    if ('exit' in line) all.push([]);
  }
  return all.filter((p) => p.length > 0);
}

/** The turns the user began in a program, each up to the next one: a prompt sent while a turn runs is in that turn. */
function turns(lines: Line[]): Line[][] {
  const all: Line[][] = [];
  let runs = false;
  for (const line of lines) {
    if (isPrompt(line) && !runs) { all.push([]); runs = true; }
    if (line.from?.type === 'result') runs = false;
    if (!('exit' in line)) all.at(-1)?.push(line);
  }
  return all;
}

/** The answers to a request of the chat's, by its id. */
const requestOf = (lines: Line[], answer: Message) =>
  lines.find((l) => l.to?.type === 'control_request' && l.to.request_id === answer.response.request_id)?.to;

function walkRequests(turn: Line[]): Walk {
  const walk = startWalk(modelText('window/claude-code-requests'));
  const names: Record<string, string> = {};
  const nameOf = (id: string) => names[id];
  let asked = 0;
  for (const { to, from } of turn) {
    if (isRequest(to, 'interrupt')) walk.do('stop', 'turn');
    if (to?.type === 'control_response') walk.do(to.response.response.behavior, nameOf(to.response.request_id));
    if (isRequest(from, 'can_use_tool')) {
      const name = ['first', 'second'][asked++];
      names[from!.request_id] = names[from!.request.tool_use_id] = name;
      walk.do('asks', name);
    }
    if (from?.type === 'control_cancel_request') walk.do('withdraws', nameOf(from.request_id));
    if (from?.type === 'control_response' && isRequest(requestOf(turn, from), 'interrupt')) walk.do('confirms', 'turn');
    if (from?.type === 'user') for (const { tool_use_id } of results(from)) if (nameOf(tool_use_id)) walk.do('returns', nameOf(tool_use_id));
    if (from?.type === 'result' && walk.stateOf('turn') !== 'Ended') walk.do('ends', 'turn');
  }
  return walk;
}

function walkTurn(turn: Line[]): Walk {
  const walk = startWalk(modelText('window/claude-code-turn'));
  /** Tools that run side by side are one `call`, from the first's start to the last's result. */
  const running = new Set<string>();
  const agents = new Set<string>();
  for (const line of turn) {
    const { to, from } = line;
    if (isPrompt(line) && line !== turn[0]) walk.do('addPrompt', 'turn');
    if (isRequest(to, 'interrupt')) walk.do('stop', 'turn');
    if (!from) continue;
    const own = walk.stateOf('turn') === 'OnItsOwn';
    if (from.parent_tool_use_id) { walk.do('works', 'helper'); continue; }
    switch (kindOf(line)) {
      case 'system/init': walk.do(walk.stateOf('turn') === 'Over' ? 'beginsItself' : 'begins', 'turn'); break;
      case 'system/status': if (from.status === 'compacting') walk.do('compacts', 'memory'); break;
      case 'system/compact_boundary': walk.do('compacted', 'memory'); break;
      case 'system/task_started':
        if (from.is_backgrounded) walk.do('startsInBackground', 'helper');
        else if (agents.has(from.tool_use_id)) walk.do('starts', 'helper');
        break;
      case 'system/task_progress': walk.do('works', 'helper'); break;
      case 'system/task_notification': if (walk.stateOf('helper') === 'InBackground') walk.do('reports', 'helper'); break;
      case 'control_response': if (isRequest(requestOf(turn, from), 'interrupt')) walk.do('confirms', 'turn'); break;
      case 'stream_event/content_block_start':
      case 'stream_event/content_block_delta': {
        const piece = String((from.event.content_block ?? from.event.delta).type);
        const step = { text: 'writes', text_delta: 'writes', thinking: 'thinks', thinking_delta: 'thinks' }[piece];
        if (step) walk.do(own ? 'saysItself' : step, own ? 'turn' : 'saying');
        break;
      }
      case 'assistant':
        for (const b of blocks(from)) {
          if (own) walk.do('saysItself', 'turn');
          else if (b.type !== 'tool_use') walk.do(from.aborted ? 'writes' : 'says', 'saying');
          else if (b.name === 'Agent') agents.add(b.id);
          else if (running.add(b.id).size === 1) walk.do('uses', 'call');
        }
        break;
      case 'user':
        for (const { tool_use_id: id, is_error } of results(from)) {
          if (agents.has(id)) walk.do('returns', 'helper');
          else if (running.delete(id) && running.size === 0) walk.do(is_error ? 'fails' : 'returns', 'call');
        }
        if (isNotice(from)) walk.do('interrupted', 'turn');
        break;
      default:
        if (from.type !== 'result') break;
        if (own) walk.do('endsItself', 'turn');
        else if (walk.stateOf('turn') === 'Interrupted') walk.do('endsInterrupted', 'turn');
        else walk.do(!from.is_error ? 'ends' : from.subtype === 'success' ? 'failsAsSuccess' : 'fails', 'turn');
    }
  }
  return walk;
}

const SETTINGS: Record<string, string> = { set_model: 'model', set_permission_mode: 'mode' };

/** A program from its start: one walk, and one more for each time a setting is asked for again. */
function walkSession(program: Line[], resuming: boolean): Walk[] {
  const started = () => {
    const walk = startWalk(modelText('window/claude-code-session'));
    walk.do(resuming ? 'startResuming' : 'startNew', 'program');
    return walk;
  };
  const walks = [started()];
  const askedIn = new Map<string, { walk: Walk; setting: string }>();
  for (const line of program) {
    const { to, from } = line;
    const [walk] = walks;
    const setting = to?.type === 'control_request' ? SETTINGS[to.request.subtype] : undefined;
    if (setting) {
      let free = walks.find((w) => w.can('choose', setting));
      if (!free) { free = started(); free.do('answers', 'program'); walks.push(free); }
      free.do('choose', setting);
      askedIn.set(to!.request_id, { walk: free, setting });
    }
    if (from?.type === 'control_response') {
      const asked = askedIn.get(from.response.request_id);
      if (asked) asked.walk.do(from.response.subtype === 'success' ? 'accepts' : 'refuses', asked.setting);
      else if (isRequest(requestOf(program, from), 'initialize')) walk.do('answers', 'program');
    }
    if (kindOf(line) === 'system/init' && walk.stateOf('prompt') === 'Sent') walk.do('announces', 'program');
    if (from?.type === 'result') {
      if (from.startup_failure_reason) walk.do('refuses', 'program');
      else if (walk.stateOf('prompt') === 'Sent') walk.do(from.is_error ? 'notSignedIn' : 'answered', 'prompt');
    }
    if ('exit' in line && walk.stateOf('program') === 'Refusing') walk.do('exitsRefused', 'program');
  }
  return walks;
}

/** The last turn of a program, and its exit. */
function walkEnd(program: Line[]): Walk {
  const walk = startWalk(modelText('window/claude-code-channel-end'));
  let request: string | null = null;
  /** Nothing in the stream says that the input was closed: what Claude does shows it. */
  const inputIsClosed = () => { if (walk.stateOf('program') === 'Alive') walk.do('closeInput', 'program'); };
  const from = program.findLastIndex((line, i) => isPrompt(line) && !program.slice(0, i).some((l, at) => isPrompt(l) && !program.slice(at, i).some((x) => x.from?.type === 'result')));
  for (const line of program.slice(from)) {
    if (isRequest(line.from, 'can_use_tool') && walk.stateOf('request') === 'None') {
      request = line.from!.request.tool_use_id;
      walk.do('asks', 'request');
    }
    if (line.to?.type === 'control_response' && walk.stateOf('request') === 'Open') walk.do('allow', 'request');
    if (line.from?.type === 'user' && results(line.from).some((r) => r.tool_use_id === request)) {
      if (walk.stateOf('request') === 'Open') { inputIsClosed(); walk.do('failsUnanswered', 'request'); }
      else walk.do('returns', 'request');
    }
    if (line.from?.type === 'result' && walk.stateOf('turn') === 'Running') walk.do('ends', 'turn');
    if ('exit' in line) {
      if (line.signal || line.exit === 143) walk.do('killed', 'program');
      else { inputIsClosed(); walk.do('exits', 'program'); }
    }
  }
  return walk;
}

/** Ended in the middle of a turn: its walks stop there. */
const CUT_SHORT = ['killed-in-turn', 'terminated-in-turn'];
const withTurns = names.filter((name) => programs(recordings[name]).some((p) => turns(p).length > 0));

describe('the recordings of Claude Code', () => {
  it('are all of one version, the one spec.md is of', () => {
    const versions = [...new Set(names.map((name) => recordings[name][0].version))];
    expect(versions).toHaveLength(1);
    expect(spec()).toContain(`Claude Code ${versions[0]}`);
  });

  it('hold no kind of record that spec.md does not list', () => {
    const kinds = new Set(names.flatMap((name) => recordings[name].map(kindOf)).filter((k) => k !== null));
    const listed = spec();
    expect(kinds.size).toBeGreaterThan(20);
    expect([...kinds].filter((kind) => !listed.includes(`\`${kind}\``))).toEqual([]);
  });

  it('spec.md lists no message that coverage.md says nothing about', () => {
    const rows = (text: string) => new Set(text.split('\n').filter((l) => l.startsWith('| `'))
      .flatMap((l) => [...l.split('|')[1].matchAll(/`([^`]+)`/g)].map((m) => m[1])));
    const covered = rows(doc('coverage'));
    expect(covered.size).toBeGreaterThan(80);
    expect([...rows(spec())].filter((message) => !covered.has(message))).toEqual([]);
  });

  // An open request whose tool fails because the input closed is the channel's end, not an answer.
  it.each(withTurns.filter((name) => name !== 'stdin-closed-with-permission'))('%s: what Claude asks is a walk of claude-code-requests', (name) => {
    for (const turn of programs(recordings[name]).flatMap(turns)) {
      const walk = walkRequests(turn);
      if (!CUT_SHORT.includes(name)) expect(walk.unfinished()).toEqual([]);
    }
  });

  it('two requests were open at once, and were answered in the other order', () => {
    for (const name of ['two-permissions', 'two-questions', 'question-and-permission']) {
      const [turn] = turns(programs(recordings[name])[0]);
      expect(walkRequests(turn).steps.join(', ')).toMatch(/^asks first, asks second, (allow|deny) second, (allow|deny) first, /);
    }
  });

  it.each(withTurns)('%s: its turns are walks of claude-code-turn', (name) => {
    for (const turn of programs(recordings[name]).flatMap(turns)) {
      const walk = walkTurn(turn);
      if (!CUT_SHORT.includes(name)) expect(walk.unfinished()).toEqual([]);
    }
  });

  it.each(names.filter((name) => recordings[name].some((l) => isRequest(l.to, 'initialize'))))('%s: its start is a walk of claude-code-session', (name) => {
    for (const program of programs(recordings[name])) {
      // A recording does not say how the program was started. These two were told to go on with a conversation.
      const resuming = name === 'resume-refused' || (name === 'resume' && program !== programs(recordings[name])[0] && isRequest(program[0].to, 'initialize'));
      if (!program.some((l) => isRequest(l.to, 'initialize'))) continue;
      const [walk] = walkSession(program, resuming);
      expect(walk.stateOf('conversation')).toBe(name === 'resume-refused' ? 'Lost' : resuming ? 'TakenUp' : 'New');
    }
  });

  it.each(withTurns.filter((name) => !['interrupt-text', 'interrupt-tool'].includes(name)))('%s: its end is a walk of claude-code-channel-end', (name) => {
    for (const program of programs(recordings[name])) {
      const walk = walkEnd(program);
      expect(walk.unfinished()).toEqual([]);
      const { exit, signal } = program.at(-1)!;
      const failed = program.findLast((l) => l.from?.type === 'result')?.from?.is_error;
      if (walk.stateOf('program') === 'Exited') expect(exit).toBe(failed ? 1 : 0);
      else expect(signal ?? exit).toBe(name === 'killed-in-turn' ? 'SIGKILL' : 143);
    }
  });

  it('an interrupt with no turn is answered, and nothing else comes', () => {
    const idle = recordings['interrupt-idle'];
    const asked = idle.findIndex((l) => isRequest(l.to, 'interrupt'));
    expect(idle.slice(asked + 1).map(kindOf)).toEqual(['control_response', null]);
  });
});

const doc = (name: string) => readFileSync(resolve(repo, `docs/design/claude-code-channel/${name}.md`), 'utf8');
const spec = () => doc('spec');
