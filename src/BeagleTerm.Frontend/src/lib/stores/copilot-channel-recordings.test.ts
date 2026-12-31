/**
 * Every recorded exchange with the real GitHub Copilot CLI (tests/fixtures/copilot-cli-channel, made by
 * scripts/record-copilot-channel.mjs) is a walk that the models of its channel allow (tests/Statewalk/models/window/copilot-cli-*.kdl).
 * Each model has a reader here, which says what every message means in it; a message that no reader knows fails the test.
 */
import { readdirSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { afterAll, describe, expect, it } from 'vitest';
import { modelText, readKdl, startWalk } from '../../test-setup/statewalk-walk';

const RECORDINGS = resolve(process.cwd(), '../../tests/fixtures/copilot-cli-channel');

interface Message {
  id?: number;
  method?: string;
  params?: Record<string, any>;
  result?: Record<string, any>;
  error?: { code: number };
}
interface Line { to?: Message; from?: Message; ends?: string; exit?: number | null }
type Walk = ReturnType<typeof startWalk>;
/** Turns the lines of one recording into steps of the model. `walk` starts the model anew. */
type Reader = (walk: () => Walk) => (line: Line, answered?: Message) => void;

/** What Copilot says of itself, in a turn or outside one. */
const DESCRIBES = new Set(['available_commands_update', 'config_option_update', 'session_info_update', 'usage_update', 'current_mode_update']);
const IN_TURN = new Set(['user_message_chunk', 'agent_message_chunk', 'agent_thought_chunk', 'tool_call', 'tool_call_update', 'plan']);

/** The `session/update` of a line, if it is one; a kind nobody listed is an error. */
function updateOf({ from }: Line): Record<string, any> | null {
  if (from?.method === undefined) return null;
  if (from.method === 'github.com/copilot/sessionEvent' || from.id !== undefined) return null;
  const update = from.method === 'session/update' ? from.params?.update : null;
  if (!update || !(DESCRIBES.has(update.sessionUpdate) || IN_TURN.has(update.sessionUpdate))) throw new Error(`no reader knows ${from.method} ${update?.sessionUpdate}`);
  return update;
}

const isWarning = (update: Record<string, any>) => update.sessionUpdate === 'agent_message_chunk' && update.content.text.startsWith('Warning: ');
const isSubagents = (update: Record<string, any>) => !!update._meta?.['github.com/copilot']?.agentId;
const opening = (message?: Message) => message?.method === 'session/new' || message?.method === 'session/load';

const session: Reader = (walk) => {
  let w: Walk | null = null;
  /** Prompts that are not answered: a second one overtakes the first. */
  let out = 0;
  /** What each setting on its way was. */
  const picks = new Map<number, string>();
  return ({ to, from, ...line }, answered) => {
    if (to?.method === 'session/new' && w?.stateOf('agent') === 'Creating') return;
    if (opening(to)) {
      const saved = to!.method === 'session/load';
      w = walk();
      w.do(saved ? 'resume' : 'openNew', 'chat');
      w.do('answersInitialize', 'agent');
      w.do(saved ? 'asksLoad' : 'asksNew', 'agent');
      return;
    }
    // BeagleTerm never closes a session of a running Copilot: nothing after it is this model's.
    if (to?.method === 'session/close') { w = null; return; }
    if (!w) return;
    if (to?.method === 'session/prompt' && out++ === 0) w.do('asks', 'turn');
    if (to?.method?.startsWith('session/set_')) {
      const value = to.params!.modeId ?? to.params!.value;
      const mode = /#(\w+)$/.exec(value)?.[1];
      picks.set(to.id!, mode ? mode[0].toUpperCase() + mode.slice(1) : 'Model');
      w.do(`pick${picks.get(to.id!)}`, 'pick');
    }
    const update = updateOf({ from, ...line });
    if (update) {
      if (isWarning(update)) w.do(w.stateOf('agent') === 'Open' ? 'warns' : 'warnsEarly', 'agent');
      else if (DESCRIBES.has(update.sessionUpdate)) w.do('describesItself', 'agent');
      else if (w.stateOf('agent') === 'Loading' && w.stateOf('past') === 'Wanted') w.do('replays', 'agent');
    }
    if (!from || from.method) return;
    if (opening(answered)) {
      if (from.error) w.do(from.error.code === -32000 ? 'refusesSignedOut' : 'loadUnknown', 'agent');
      else w.do(answered!.method === 'session/load' ? 'loads' : 'opens', 'agent');
    }
    if (answered?.method === 'session/prompt' && --out === 0) w.do('ends', 'turn');
    if (picks.has(from.id!)) w.do(from.error ? 'refuses' : `takes${picks.get(from.id!)}`, 'pick');
  };
};

const turn: Reader = (walk) => {
  let w: Walk | null = null;
  let calls: string[] = [];
  return ({ to, from, ...line }, answered) => {
    if (to?.method === 'session/prompt') {
      w ??= walk();
      w.do('asks', 'turn');
      calls = [];
    }
    if (!w) return;
    const running = w.stateOf('turn') !== 'Idle';
    // Copilot ignores a cancel between turns, and the chat offers no Stop then.
    if (to?.method === 'session/cancel' && running) w.do('stops', 'turn');
    const update = updateOf({ from, ...line });
    if (update && running && IN_TURN.has(update.sessionUpdate) && update.sessionUpdate !== 'plan') {
      const id = update.toolCallId;
      if (isSubagents(update)) w.do('subagentSpeaks', 'answer');
      else if (update.sessionUpdate === 'agent_message_chunk') w.do('says', 'answer');
      else if (update.sessionUpdate === 'agent_thought_chunk') w.do('thinks', 'answer');
      else if (update.sessionUpdate === 'tool_call') w.do('calls', ['first', 'second'][calls.push(id) - 1]);
      else if (update.status) w.do({ completed: 'completes', failed: 'fails' }[update.status as string]!, ['first', 'second'][calls.indexOf(id)]);
    }
    if (answered?.method === 'session/prompt' && from && !from.method) {
      const how = from.error ? 'refusesPrompt' : from.result!.stopReason === 'cancelled' ? 'endsCancelled' : w.stateOf('turn') === 'Cancelling' ? 'endsAnyway' : 'ends';
      w.do(how, 'turn');
    }
  };
};

const requests: Reader = (walk) => {
  let w: Walk | null = null;
  /** The model's instance for each request of the turn, by the program's id, and by the call it is about. */
  let asked = new Map<number, string>();
  let about = new Map<string, string>();
  const open = () => ['first', 'second', 'question'].filter((i) => ['Shown', 'Next', 'Last'].includes(w!.stateOf(i)));
  return ({ to, from, ...line }, answered) => {
    if (to?.method === 'session/prompt') { w = null; asked = new Map(); about = new Map(); }
    if (from?.method && from.id !== undefined) {
      const permission = from.method === 'session/request_permission';
      if (!permission && from.method !== 'elicitation/create') throw new Error(`no reader knows the request ${from.method}`);
      w ??= walk();
      const instance = !permission ? 'question' : about.size === 0 ? 'first' : 'second';
      asked.set(from.id, instance);
      if (permission) about.set(from.params!.toolCall.toolCallId, instance);
      w.do(['asked', 'askedBeside', 'askedThird'][open().length], instance);
    }
    if (!w) return;
    if (to && !to.method && asked.has(to.id!)) {
      // An error or a cancel is the session server's answer, when the user stopped or the call is over.
      const answer = to.result?.outcome?.optionId ?? to.result?.action ?? 'cancel';
      const instance = asked.get(to.id!)!;
      if (answer !== 'cancel' && open().includes(instance)) w.do(/^(allow|accept)/.test(answer) ? 'accept' : 'refuse', instance);
    }
    if (to?.method === 'session/cancel' && w.stateOf('turn') === 'Running') w.do('stops', 'turn');
    const update = updateOf({ from, ...line });
    const settled = update?.sessionUpdate === 'tool_call_update' && update.status ? about.get(update.toolCallId) : undefined;
    if (settled && open().includes(settled))
      w.do({ Shown: 'endedByAgent', Next: 'nextEndedByAgent', Last: 'lastEndedByAgent' }[w.stateOf(settled)]!, settled);
    if (answered?.method === 'session/prompt' && from && !from.method) w.do('ends', 'turn');
  };
};

const channelEnd: Reader = (walk) => {
  const w = walk();
  let open = new Set<number>();
  let over = false;
  const about = new Map<string, number>();
  const settle = (id: number | undefined) => { if (id !== undefined && open.delete(id) && open.size === 0) w.do('answer', 'agent'); };
  return ({ to, from, ends, ...line }, answered) => {
    if (over) return;
    if (ends) {
      over = true;
      const state = w.stateOf('agent');
      if (ends === 'input closed') w.do('close', 'chat');
      else w.do(state === 'Starting' ? 'exitsAtStart' : state === 'Idle' ? 'exits' : 'exitsInTurn', 'agent');
      return;
    }
    if (to?.method === 'session/prompt') w.do('asks', 'agent');
    if (to?.method === 'session/cancel') for (const id of open) settle(id);
    if (to && !to.method) settle(to.id);
    if (from?.method && from.id !== undefined) {
      if (open.size === 0) w.do('asksPermission', 'agent');
      open.add(from.id);
      if (from.params!.toolCall) about.set(from.params!.toolCall.toolCallId, from.id);
    }
    const update = updateOf({ from, ...line });
    if (update?.sessionUpdate === 'tool_call_update' && update.status) settle(about.get(update.toolCallId));
    if (update?.sessionUpdate === 'agent_message_chunk' && !isSubagents(update) && w.stateOf('agent') === 'InTurn') w.do('says', 'agent');
    if (!from || from.method) return;
    if (opening(answered) && from.result && w.stateOf('agent') === 'Starting') w.do('opens', 'agent');
    if (answered?.method === 'session/prompt') { for (const id of open) settle(id); w.do('ends', 'agent'); }
  };
};

/**
 * What no recording shows: the chat's own moves (it gives up, it is closed later), what depends on the moment, and three requests open at
 * once, which a call ended behind the one on screen needs too: the refusal that ends it answers the one on screen.
 */
const MODELS: Record<string, { read: Reader; unrecorded: string[] }> = {
  'copilot-cli-session': { read: session, unrecorded: [] },
  'copilot-cli-turn': { read: turn, unrecorded: ['endsAnyway', 'saysLate', 'waitsTooLong'] },
  'copilot-cli-requests': { read: requests, unrecorded: ['askedLate', 'askedThird', 'lastEndedByAgent', 'nextEndedByAgent', 'waitsTooLong'] },
  'copilot-cli-channel-end': { read: channelEnd, unrecorded: ['closeEnded', 'exitsBeforeWord', 'turnFails'] }
};

/** Recordings of what BeagleTerm does not do: the model must not allow them. */
const BEYOND: Record<string, string[]> = {
  // A second prompt takes the place of the running one; the session server's queue holds it back instead.
  'overtaking-prompt': ['copilot-cli-turn', 'copilot-cli-channel-end'],
  // The permission is answered while the question asked before it is on screen.
  'question-beside-refusal': ['copilot-cli-requests'],
  // It never had a session, and the chat says how to sign in.
  'signed-out': ['copilot-cli-channel-end']
};

const recordings = readdirSync(RECORDINGS).filter((f) => f.endsWith('.jsonl')).map((f) => f.slice(0, -'.jsonl'.length));

describe.each(Object.entries(MODELS))('%s', (name, { read, unrecorded }) => {
  const text = modelText(`window/${name}`);
  const walked = new Set<string>();

  function replay(recording: string) {
    const lines = readFileSync(resolve(RECORDINGS, `${recording}.jsonl`), 'utf8').trim().split('\n').slice(1).map((l) => JSON.parse(l) as Line);
    const walks: Walk[] = [];
    const next = read(() => { walks.push(startWalk(text)); return walks.at(-1)!; });
    const calls = new Map<number, Message>();
    lines.forEach((line, i) => {
      if (line.to?.method && line.to.id !== undefined) calls.set(line.to.id, line.to);
      try { next(line, line.from && !line.from.method ? calls.get(line.from.id!) : undefined); }
      catch (e) { throw new Error(`line ${i + 2}: ${(e as Error).message}`); }
    });
    for (const w of walks) for (const step of w.steps) walked.add(String(step).split(' ')[0]);
  }

  it.each(recordings)('allows %s', (recording) => {
    if (BEYOND[recording]?.includes(name)) expect(() => replay(recording)).toThrow();
    else replay(recording);
  });

  afterAll(() => {
    const actions = readKdl(text).filter((n) => n.name === 'machine').flatMap((m) => m.children.filter((c) => c.name === 'action').map((a) => a.args[0]));
    expect(actions.filter((a) => !walked.has(a)).sort()).toEqual(unrecorded);
  });
});

it('the recordings are of one version, and name no person, place or account', () => {
  const texts = recordings.map((r) => readFileSync(resolve(RECORDINGS, `${r}.jsonl`), 'utf8'));
  expect(new Set(texts.map((t) => JSON.parse(t.split('\n')[0]).program))).toEqual(new Set(['GitHub Copilot CLI']));
  expect(new Set(texts.map((t) => JSON.parse(t.split('\n')[0]).version ?? '1.0.129'))).toEqual(new Set(['1.0.129']));
  for (const text of texts) expect(text).not.toMatch(/\/home\/\w|\/Users\/|\/tmp\/|\/var\/|@[\w-]+\.\w|gh[opsu]_|token"/i);
});
