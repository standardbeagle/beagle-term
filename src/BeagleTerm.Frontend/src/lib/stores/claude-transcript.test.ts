import { describe, expect, it } from 'vitest';
import type { ChatMessage, ProseMessage, ThinkingEntry, ToolCallEntry } from './ai-chat.svelte';
import { agentGone, runningCall, subagentOf } from './chat-turns';
import { layoutTranscript } from './chat-turn-fold';
import { createClaudeTranscript } from './claude-transcript';
import { classifyClaudeMessage } from '$lib/utils/claude-messages';

// Records as the CLI (2.1.358, --include-partial-messages) sends them, shortened.
const at = (s: number) => new Date(Date.UTC(2026, 11, 30, 12, 0, s)).toISOString();
const event = (e: object, extra: object = {}) => ({ type: 'stream_event', event: e, parent_tool_use_id: null, ...extra });
const starts = (id: string) => event({ type: 'message_start', message: { id } });
const block = (type: string) => event({ type: 'content_block_start', index: 0, content_block: { type } });
const piece = (text: string) => event({ type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text } });
const says = (id: string, content: object, extra: object = {}) =>
  ({ type: 'assistant', message: { id, content: [content], stop_reason: null }, parent_tool_use_id: null, ...extra });
const text = (id: string, t: string, extra: object = {}) => says(id, { type: 'text', text: t }, extra);
const call = (msg: string, id: string, name: string, input: object, extra: object = {}) =>
  says(msg, { type: 'tool_use', id, name, input }, extra);
const result = (id: string, content: unknown, extra: object = {}, own: object = {}) =>
  ({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: id, content, ...own }] }, ...extra });
const interrupted = { type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] } };
const ended = (input: number, output: number, extra: object = {}) =>
  ({ type: 'result', subtype: 'success', is_error: false, usage: { input_tokens: input, output_tokens: output }, ...extra });
const stopped = ended(0, 0, { subtype: 'error_during_execution', is_error: true, terminal_reason: 'aborted_streaming' });
const prompt = (content: string): ChatMessage => ({ id: `prompt ${content}`, role: 'user', content, timestamp: new Date() });

function chat(first: ChatMessage[] = []) {
  const transcript = createClaudeTranscript();
  let messages = first;
  return {
    get messages() { return messages; },
    ask(content: string) { messages = [...messages, prompt(content)]; },
    hear(...records: object[]) {
      for (const record of records) {
        const msg = classifyClaudeMessage(record);
        if (['partial', 'assistant', 'user', 'task', 'result'].includes(msg.type)) messages = transcript.apply(messages, msg as never);
      }
      return messages;
    },
    get said() { return messages.filter((m): m is ProseMessage => m.role === 'assistant'); },
    call(id: string) { return messages.find((m) => m.id === id) as ToolCallEntry; }
  };
}

describe('text as it is written', () => {
  it('grows one message, and the record that says it whole takes its place', () => {
    const c = chat();
    c.hear(starts('m1'), block('text'), piece('Hel'));
    const id = c.said[0].id;
    c.hear(piece('lo'));
    expect(c.said.map((m) => [m.id, m.content, m.isStreaming])).toEqual([[id, 'Hello', true]]);
    c.hear(text('m1', 'Hello.'));
    expect(c.said.map((m) => [m.id, m.content])).toEqual([[id, 'Hello.']]);
  });

  it('gives the same transcript with the pieces and without them (a replay has none)', () => {
    const whole = [text('m1', 'One.'), text('m1', 'Two.'), call('m1', 't1', 'Bash', { command: 'ls' }), result('t1', 'a'), text('m2', 'Done.'), ended(3, 4)];
    const pieces = [starts('m1'), block('text'), piece('On'), whole[0], block('text'), piece('Tw'), piece('o'), whole[1], block('tool_use'),
      whole[2], whole[3], starts('m2'), block('text'), piece('Do'), whole[4], whole[5]];
    const seen = (records: object[]) => chat().hear(...records).map((m) => [m.role, m.content, m.isStreaming ?? false]);
    expect(seen(pieces)).toEqual(seen(whole));
    expect(seen(whole)).toEqual([['assistant', 'One.\n\nTwo.', false], ['tool', 'a', false], ['assistant', 'Done.', false]]);
  });

  it('waits for the record when it joined in the middle of a text', () => {
    const c = chat();
    c.hear(piece('rest of it'));
    expect(c.messages).toEqual([]);
    c.hear(text('m1', 'The rest of it.'));
    expect(c.said.map((m) => m.content)).toEqual(['The rest of it.']);
  });

  it('keeps text after a tool under the tool, also within one message', () => {
    const c = chat();
    c.hear(text('m1', 'Before.'), call('m1', 't1', 'Bash', { command: 'ls' }), result('t1', ''), starts('m1'), block('text'), piece('After'));
    expect(c.messages.map((m) => m.role)).toEqual(['assistant', 'tool', 'assistant']);
  });

  it('leaves the entries it does not touch as they are, so only the growing one is painted', () => {
    const c = chat();
    c.hear(text('m1', 'Before.'), call('m1', 't1', 'Bash', { command: 'ls' }), result('t1', 'x'), starts('m2'), block('text'), piece('A'));
    const before = layoutTranscript(c.messages, {});
    const after = layoutTranscript(c.hear(piece('B')), {});
    expect(after.map((item, i) => item === before[i])).toEqual([true, true, false]);
  });
});

describe('the work', () => {
  it('keeps each call in its place, with its change, its output and its time', () => {
    const c = chat();
    c.hear(call('m1', 't1', 'Edit', { file_path: '/w/a.js', old_string: 'one', new_string: 'two' }, { timestamp: at(0) }));
    expect(c.call('t1')).toMatchObject({ state: 'running', change: { hunks: [{ lines: ['-one', '+two'] }] } });
    expect(runningCall(c.messages)?.name).toBe('Edit');
    c.hear(result('t1', 'updated', { timestamp: at(4), tool_use_result: {
      filePath: '/w/a.js', structuredPatch: [{ oldStart: 1, newStart: 1, lines: [' zero', '-one', '+two'] }] } }));
    const done = c.call('t1');
    expect(done).toMatchObject({ state: 'done', change: { path: '/w/a.js', hunks: [{ lines: [' zero', '-one', '+two'] }] } });
    expect(done.endedAt!.getTime() - done.timestamp!.getTime()).toBe(4000);
    expect(runningCall(c.messages)).toBeUndefined();
  });

  it('says that a call failed, with what it answered', () => {
    const c = chat();
    c.hear(call('m1', 't1', 'Bash', { command: 'npm test' }), result('t1', 'Exit code 1\nno', { tool_use_result: 'Error: Exit code 1\nno' }, { is_error: true }));
    expect(c.call('t1')).toMatchObject({ state: 'failed', content: 'Exit code 1\nno' });
  });

  it('is one call when it is sent again', () => {
    const c = chat();
    c.hear(call('m1', 't1', 'Bash', {}), call('m1', 't1', 'Bash', { command: 'ls' }));
    expect(c.messages.map((m) => m.role === 'tool' && m.input)).toEqual([{ command: 'ls' }]);
  });

  it('keeps thinking as an entry of its own, with how long it took', () => {
    const c = chat();
    c.hear(starts('m1'), block('thinking'), event({ type: 'content_block_delta', index: 0, delta: { type: 'thinking_delta', thinking: 'Hm' } }));
    expect(c.messages[0]).toMatchObject({ role: 'thinking', state: 'running', content: 'Hm' });
    c.hear(says('m1', { type: 'thinking', thinking: 'Hmm.' }, { timestamp: at(9), thinking_duration_ms: 5000 }));
    const thought = c.messages[0] as ThinkingEntry;
    expect(c.messages).toHaveLength(1);
    expect(thought).toMatchObject({ state: 'done', content: 'Hmm.' });
    expect(thought.endedAt!.getTime() - thought.timestamp!.getTime()).toBe(5000);
  });
});

describe('an earlier conversation', () => {
  const seeded = (content: unknown) => ({ type: 'user', beagleterm_seed: true, message: { role: 'user', content } });
  const stop = seeded([{ type: 'text', text: '[Request interrupted by user]' }]);
  const stopped = (...records: object[]) => chat().hear(...records).filter((m) => 'interrupted' in m && m.interrupted).map((m) => m.content);

  it('marks the prompt that was stopped before any answer, not the answer before it', () => {
    expect(stopped(seeded('one'), text('m1', 'Answer one.'), seeded('two'), stop)).toEqual(['two']);
  });

  it('marks what the stopped turn said last', () => {
    expect(stopped(seeded('one'), text('m1', 'Answer one.'), seeded('two'), text('m2', 'Answer'), stop)).toEqual(['Answer']);
  });
});

describe('subagents', () => {
  const agent = (id: string, description: string, extra: object = {}) =>
    call('m1', id, 'Agent', { description, subagent_type: 'Explore', prompt: 'Look.', ...extra });
  const task = (subtype: string, id: string, extra: object = {}) => ({ type: 'system', subtype, tool_use_id: id, task_id: `task-${id}`, ...extra });
  const under = (id: string) => ({ parent_tool_use_id: id });

  it('shows several at once, each with its assignment, what it does, its own calls and its report', () => {
    const c = chat();
    c.hear(agent('a', 'read it'), task('task_started', 'a'), agent('b', 'count it'), task('task_started', 'b'),
      task('task_progress', 'a', { description: 'Reading a.js' }),
      call('s1', 'a1', 'Read', { file_path: '/w/a.js' }, under('a')), call('s2', 'b1', 'Bash', { command: 'wc' }, under('b')),
      text('s1', 'inner words', under('a')), result('b1', '3', under('b')));
    expect(c.call('a')).toMatchObject({ state: 'running', subagent: { name: 'Explore', assignment: 'read it', doing: 'Reading a.js' } });
    expect(layoutTranscript(c.messages, {}).map((i) => i.kind === 'call' && [i.call.id, i.nested.map((n) => n.id)]))
      .toEqual([['a', ['a1']], ['b', ['b1']]]);
    expect(c.said).toEqual([]);
    expect(subagentOf(c.messages, 'a1')?.id).toBe('a');
    expect(subagentOf(c.messages, 'a')).toBeUndefined();

    c.hear(task('task_notification', 'a', { status: 'completed', summary: 'total' }), result('a', [{ type: 'text', text: 'wrapped total' }]));
    expect(c.call('a')).toMatchObject({ state: 'done', content: 'total' });
    expect(c.call('b').state).toBe('running');
  });

  it('goes on in the background after the turn, until it reports', () => {
    const c = chat();
    c.hear(agent('a', 'long one', { run_in_background: true }), result('a', 'Async agent launched', { tool_use_result: { status: 'async_launched' } }),
      call('s1', 'a1', 'Bash', { command: 'sleep' }, under('a')), text('m2', 'Started.'), ended(1, 1));
    expect([c.call('a').state, c.call('a1').state]).toEqual(['running', 'running']);
    c.hear(task('task_notification', 'a', { status: 'failed', summary: 'no disk' }));
    expect(c.call('a')).toMatchObject({ state: 'failed', content: 'no disk' });
  });

  it('that could not be started says why, also when it was to run in the background', () => {
    const c = chat();
    c.hear(agent('a', 'long one', { run_in_background: true }), result('a', 'The user said no', {}, { is_error: true }), ended(1, 1));
    expect(c.call('a')).toMatchObject({ state: 'failed', content: 'The user said no' });
  });

  it('takes its unfinished calls with it when it is over, after the turn', () => {
    const c = chat();
    c.hear(agent('a', 'long one', { run_in_background: true }), result('a', 'Async agent launched', { tool_use_result: { status: 'async_launched' } }),
      call('s1', 'a1', 'Bash', { command: 'sleep' }, under('a')), ended(1, 1), task('task_notification', 'a', { status: 'failed', summary: 'x' }));
    expect(c.call('a1').state).toBe('interrupted');
  });

  it('is not what Claude does now, once it is in the background', () => {
    const c = chat();
    c.hear(agent('a', 'long one', { run_in_background: true }), result('a', 'Async agent launched', { tool_use_result: { status: 'async_launched' } }));
    expect(runningCall(c.messages)).toBeUndefined();
  });

  it('does not outlive Claude', () => {
    const c = chat();
    c.hear(agent('a', 'long one', { run_in_background: true }), ended(1, 1));
    expect(agentGone(c.messages)[0]).toMatchObject({ state: 'interrupted' });
  });
});

describe('an interrupted answer', () => {
  it('says so, and leaves the figures of the answer before alone', () => {
    const c = chat([prompt('one')]);
    c.hear(text('m1', 'First.'), ended(10, 20));
    c.ask('two');
    c.hear(starts('m2'), block('text'), piece('Sec'), text('m2', 'Seco', { aborted: true }), interrupted, stopped);
    expect(c.said.map((m) => [m.content, m.interrupted ?? false, m.usage?.outputTokens])).toEqual([['First.', false, 20], ['Seco', true, undefined]]);
  });

  it('marks the prompt when nothing was answered, not an earlier answer', () => {
    const c = chat([prompt('one')]);
    c.hear(text('m1', 'First.'), ended(10, 20));
    c.ask('two');
    c.hear(interrupted, stopped);
    expect(c.messages.filter((m) => m.interrupted).map((m) => m.content)).toEqual(['two']);
    expect(c.said[0].usage?.outputTokens).toBe(20);
  });

  it('is the answer overtaken by Ctrl+Enter, also when the next prompt is on screen first', () => {
    const c = chat([prompt('one')]);
    c.hear(starts('m1'), block('text'), piece('Fir'));
    c.ask('two');
    c.hear(piece('st'), text('m1', 'First', { aborted: true }), interrupted, stopped);
    expect(c.messages.map((m) => [m.content, m.interrupted ?? false])).toEqual([['one', false], ['First', true], ['two', false]]);
    c.hear(text('m2', 'Second.'), ended(5, 6));
    expect(c.said.map((m) => [m.content, m.usage?.outputTokens])).toEqual([['First', undefined], ['Second.', 6]]);
  });

  it('stops the call that was running', () => {
    const c = chat([prompt('one')]);
    c.hear(call('m1', 't1', 'Bash', { command: 'sleep 9' }), interrupted, stopped);
    expect(c.call('t1')).toMatchObject({ state: 'interrupted', interrupted: true });
  });

  it('puts no figures on an earlier answer when this turn said nothing', () => {
    const c = chat([prompt('one')]);
    c.hear(text('m1', 'First.'), ended(10, 20));
    c.ask('two');
    c.hear(call('m2', 't1', 'Bash', { command: 'ls' }), result('t1', ''), ended(1, 2));
    expect(c.said[0].usage?.outputTokens).toBe(20);
  });
});
