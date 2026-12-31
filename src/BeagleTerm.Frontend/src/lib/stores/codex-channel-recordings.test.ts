/**
 * What the real codex-acp said (tests/fixtures/codex-channel, recorded by scripts/record-codex-channel.mjs) is a walk that the Codex
 * models allow (tests/Statewalk/models/window/codex-*.kdl). The program is real and the words of its model are made up. The walks are read off the messages,
 * so a new recording needs only its line below.
 */
import { readdirSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { modelText, startWalk, type Walk } from '../../test-setup/statewalk-walk';

const RECORDINGS = resolve(process.cwd(), '../../tests/fixtures/codex-channel');

interface Message {
  id?: number | string;
  method?: string;
  params?: Record<string, any>;
  result?: Record<string, any>;
  error?: { code: number; message: string };
}
interface Entry { from?: 'client' | 'agent'; message?: Message; event?: 'exited' | 'started again'; signal?: string | null }

/** One thing that passed: a request, a notification, the answer to `to`, or the adapter's end. */
interface Step { from?: 'client' | 'agent'; method?: string; params: Record<string, any>; to?: string; request?: unknown; message: Message; killed?: boolean; restarted?: boolean }

function stepsOf(name: string): Step[] {
  const { channel } = JSON.parse(readFileSync(resolve(RECORDINGS, `${name}.json`), 'utf8')) as { channel: Entry[] };
  const asked = new Map<string, string>();
  return channel.map(({ from, message = {}, event, signal }) => {
    if (event) return { message, params: {}, killed: event === 'exited' && signal === 'SIGKILL', restarted: event === 'started again' };
    if (message.method) {
      if (message.id !== undefined) asked.set(`${from} ${message.id}`, message.method);
      return { from, method: message.method, params: message.params ?? {}, request: message.id, message };
    }
    return { from, to: asked.get(`${from === 'client' ? 'agent' : 'client'} ${message.id}`), params: {}, request: message.id, message };
  });
}

/** A walk by the step it is at. A model that walks one prompt or one start begins anew with the next. */
type Reader = (walk: Walk, step: Step) => void;

const plainWords = (option: string | undefined) => !!option && /^(allow|accept)/.test(option);
const asksUser = ({ from, method }: Step) => from === 'agent' && (method === 'session/request_permission' || method === 'elicitation/create');

/** codex-session: every session the recording opens, and all its prompts. */
function sessions(): Reader {
  let commandsHeld = false;
  const describes = (walk: Walk) => { if (walk.can('describes', 'commands')) walk.do('describes', 'commands'); };
  const collaboration = (options: { id: string; currentValue: string }[] | undefined) =>
    options?.find((o) => o.id === 'collaboration_mode')?.currentValue === 'plan' ? 'Plan' : 'Default';
  return (walk, { from, method, params, to, message }) => {
    const update = params.update as Record<string, any> | undefined;
    if (to === 'session/new' || to === 'session/load') {
      if (message.error?.code === -32000) walk.do('needsSignIn', 'session');
      // The daemon goes on with session/new then, and says nothing yet.
      else if (message.error) return;
      // Nothing is replayed before the answer to session/new, whether or not a load was refused before it.
      else walk.do(to === 'session/load' ? 'loads' : 'startsAnew', 'session');
      // What came before the answer the daemon keeps until the window has its chat.
      if (commandsHeld) describes(walk);
      commandsHeld = false;
    }
    if (update?.sessionUpdate === 'available_commands_update') {
      if (walk.stateOf('session') === 'Starting') commandsHeld = true;
      else describes(walk);
    }
    if (update?.sessionUpdate === 'config_option_update' && collaboration(update.configOptions) !== walk.stateOf('mode')) walk.do('changes', 'mode');
    if (to === 'session/set_config_option' && message.result && collaboration(message.result.configOptions) !== walk.stateOf('mode')) walk.do('picked', 'mode');
    if (from === 'client' && method === 'session/prompt') walk.do('send', 'prompt');
    if (to === 'session/prompt') walk.do(message.error ? 'signInLost' : 'answers', 'prompt');
  };
}

/** codex-turn: one prompt. Of several calls the first is followed; text before a call is not modelled. */
function turn(): Reader {
  let call: string | undefined;
  let failedModel = false;
  let errorText = false;
  let stopped = false;
  return (walk, { from, method, params, to, message }) => {
    if (from === 'client' && method === 'session/cancel') {
      stopped = true;
      walk.do('stop', 'turn');
    }
    if (to === 'session/prompt') {
      if (message.error) {
        // The text was the error's, and the answer is an error as well.
        if (errorText) walk.do('writes', 'answer');
        walk.do('fails', 'turn');
      } else if (message.result!.stopReason === 'cancelled') walk.do(stopped ? 'cancelled' : 'cancelsItself', 'turn');
      else walk.do(errorText ? 'endsWithErrorAsText' : 'ends', 'turn');
    }
    const update = params.update as Record<string, any> | undefined;
    switch (update?.sessionUpdate) {
      case 'session_info_update':
        failedModel ||= update._meta?.codex?.threadStatus?.type === 'systemError';
        break;
      case 'agent_thought_chunk':
        if (walk.stateOf('thought') === 'None') walk.do('thinks', 'thought');
        break;
      case 'agent_message_chunk':
        if (failedModel) errorText = true;
        else if (walk.stateOf('answer') === 'Nothing') walk.do('writes', 'answer');
        break;
      case 'compaction_update':
        walk.do(update.status === 'in_progress' ? 'compacts' : 'compacted', 'compaction');
        break;
      case 'tool_call':
        if (call) break;
        call = update.toolCallId;
        walk.do('calls', 'call');
        break;
      case 'tool_call_update':
        if (update.toolCallId === call && (update.status === 'completed' || update.status === 'failed'))
          walk.do(update.status === 'completed' ? 'callEnds' : 'callFails', 'call');
    }
  };
}

/** codex-requests: one prompt. Of two commands at once the second takes the question's part: it waits, and is answered, as that does. */
function requests(): Reader {
  const instanceOf = new Map<unknown, 'permission' | 'question' | 'plan'>();
  let stopped = false;
  return (walk, step) => {
    const { from, method, params, to, message, request } = step;
    const at = (instance: string) => walk.stateOf(instance);
    if (asksUser(step)) {
      const instance = params.toolCall?.kind === 'switch_mode' ? 'plan'
        : method === 'elicitation/create' || at('permission') !== 'Unasked' ? 'question' : 'permission';
      instanceOf.set(request, instance);
      if (instance === 'plan') walk.do('proposes', 'plan');
      else if (instance === 'permission') walk.do(at('question') === 'Shown' ? 'asksToRunToo' : 'asksToRun', 'permission');
      else walk.do(at('permission') === 'Shown' ? 'asksToo' : 'asks', 'question');
    }
    if (from === 'client' && method === 'session/cancel') {
      stopped = true;
      walk.do('stop', 'prompt');
    }
    // Codex takes back what is open at a stop; the daemon has done so already.
    if (method === '$/cancel_request' && !stopped) walk.do('timesOut', instanceOf.get(params.requestId)!);
    if (from === 'client' && !method && instanceOf.has(request) && !stopped) {
      const instance = instanceOf.get(request)!;
      const option = message.result?.outcome?.optionId as string | undefined;
      if (instance === 'plan') walk.do(option === 'implement_plan' ? 'carryOut' : 'keepPlanning', 'plan');
      else if (instance === 'permission') walk.do(plainWords(option) ? 'allow' : 'refuse', 'permission');
      else walk.do(plainWords(option ?? message.result?.action) ? 'answer' : 'decline', 'question');
    }
    if (to === 'session/prompt') walk.do(message.result?.stopReason !== 'cancelled' ? 'ends' : stopped ? 'cancelled' : 'cancelsItself', 'prompt');
  };
}

/** codex-channel-end: all prompts of a chat, and what ends its programs. Of what is asked the first is followed. */
function channelEnd(): Reader {
  let prompts = 0;
  let asked: unknown;
  return (walk, step) => {
    const { from, method, to, message, request, killed } = step;
    if (from === 'client' && method === 'session/prompt' && ++prompts > 1) walk.do('sendNext', 'prompt');
    if (asksUser(step) && asked === undefined) {
      asked = request;
      walk.do('asks', 'request');
    }
    if (from === 'client' && !method && asked !== undefined && request === asked) walk.do('allow', 'request');
    if (to === 'session/prompt') {
      if (message.error) expect(message.error.code).toBe(1001);
      walk.do(message.error ? 'crashes' : 'answers', message.error ? 'codex' : 'prompt');
    }
    if (killed) walk.do('dies', 'adapter');
  };
}

const MODELS = {
  'codex-session': { reader: sessions, begins: ({ method, from }: Step) => from === 'client' && method === 'initialize' },
  'codex-turn': { reader: turn, begins: ({ method, from }: Step) => from === 'client' && method === 'session/prompt' },
  'codex-requests': { reader: requests, begins: ({ method, from }: Step) => from === 'client' && method === 'session/prompt' },
  'codex-channel-end': { reader: channelEnd, begins: ({ method, from }: Step) => from === 'client' && method === 'initialize' }
};
type Model = keyof typeof MODELS;

const ALL: Model[] = ['codex-session', 'codex-turn', 'codex-requests', 'codex-channel-end'];
/** Every recording, and the models it is a walk of. A model that leaves out what a recording is about is not among them. */
const WALKS: Record<string, Model[]> = {
  'adapter-dies': ['codex-channel-end'],
  'cancel-open-request': ['codex-session', 'codex-turn', 'codex-requests'],
  'cancel-text': ['codex-session', 'codex-turn', 'codex-requests'],
  'codex-crashes': ['codex-turn', 'codex-channel-end'],
  'command-refused': ALL,
  compaction: ALL,
  'file-edit': ALL,
  'mcp-question': ALL,
  'model-fails': ALL,
  'own-review': ALL,
  'question-and-plan': ALL,
  resumed: ALL,
  settings: ALL,
  'sign-in-lost': ['codex-session', 'codex-turn'],
  'signed-out': ['codex-session'],
  subagent: ALL,
  'turn-with-command': ALL,
  'two-requests': ALL,
  'usage-limit': ['codex-turn']
};

/** The walks of a model that a recording holds, taken step by step; each ends where the model may end. */
function walked(recording: string, model: Model): string[][] {
  const { reader, begins } = MODELS[model];
  const walks: { walk: Walk; read: Reader }[] = [];
  for (const step of stepsOf(recording)) {
    if (begins(step)) walks.push({ walk: startWalk(modelText(`window/${model}`)), read: reader() });
    walks.at(-1)?.read(walks.at(-1)!.walk, step);
  }
  for (const { walk } of walks) expect(walk.unfinished()).toEqual([]);
  return walks.map(({ walk }) => [...walk.steps]);
}

describe('recordings of the real codex-acp', () => {
  it('are all walked', () => {
    expect(readdirSync(RECORDINGS).filter((f) => f.endsWith('.json')).map((f) => f.slice(0, -5)).sort()).toEqual(Object.keys(WALKS).sort());
  });

  for (const [recording, models] of Object.entries(WALKS)) {
    it.each(models)(`${recording} is a walk of %s`, (model) => {
      const walks = walked(recording, model);
      expect(walks.length).toBeGreaterThan(0);
    });
  }

  it('hold what the models say of Codex alone', () => {
    // It cancels its own turn when a command is refused, though nobody asked it to.
    expect(walked('command-refused', 'codex-requests')).toEqual([['asksToRun permission', 'refuse permission', 'cancelsItself prompt']]);
    // Stopped, it says no more about the call it was asking for.
    expect(walked('cancel-open-request', 'codex-turn')).toEqual([['calls call', 'stop turn', 'cancelled turn']]);
    // The model's error is its answer.
    expect(walked('model-fails', 'codex-turn')).toEqual([['endsWithErrorAsText turn']]);
    // Two requests are open at once.
    expect(walked('two-requests', 'codex-requests')).toEqual([
      ['asksToRun permission', 'asksToo question', 'allow permission', 'answer question', 'ends prompt']
    ]);
    // The plan is asked about, and carried out, inside the prompt that made it.
    expect(walked('question-and-plan', 'codex-requests')).toEqual([
      ['asks question', 'answer question', 'proposes plan', 'carryOut plan', 'ends prompt']
    ]);
    // Codex dies, and the same chat goes on.
    expect(walked('codex-crashes', 'codex-channel-end')).toEqual([
      ['answers prompt', 'sendNext prompt', 'crashes codex', 'sendNext prompt', 'answers prompt']
    ]);
  });
});
