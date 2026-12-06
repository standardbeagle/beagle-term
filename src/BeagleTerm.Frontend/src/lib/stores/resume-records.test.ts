import { describe, expect, it, vi } from 'vitest';
import {
  chatInitFromRecord, chatRestart, recordFits, restartLabel, resumeFromRecord, resumeRecords,
  RESUME_NOWHERE, RESUME_UNFIT, type ResumeTarget
} from './resume-records';
import { parseResumeRecord, parseResumeRecords, parseResumable, type ResumeRecord } from '$lib/utils/process-resume';

const ID = '3de68b43-1c2d-4e5f-8a9b-0c1d2e3f4a5b';
const pipesArgv = ['claude', '-p', '--input-format', 'stream-json', '--output-format', 'stream-json', '--verbose', '--resume', ID];
const claudeChat: ResumeRecord = { kind: 'argv', argv: pipesArgv, cwd: '/src', synthesized: true };
const terminal: ResumeRecord = { kind: 'argv', argv: ['claude', '--dangerously-skip-permissions', '--resume', ID], cwd: '/src' };
const copilot: ResumeRecord = { kind: 'copilot', agentSessionId: 'sdk-1', model: 'gpt-5', synthesized: true };
const acp: ResumeRecord = { kind: 'acp', agentSessionId: 'agent-1', command: 'gemini --experimental-acp', cwd: '/w', synthesized: true };

describe('the wire', () => {
  it('reads every kind, and drops what it cannot run', () => {
    expect(parseResumeRecords({
      a: { argv: ['nvim'], cwd: '/src' },
      b: { kind: 'argv', argv: pipesArgv, synthesized: true },
      c: { kind: 'copilot', agentSessionId: 'sdk-1', model: 'gpt-5', synthesized: true },
      d: { kind: 'acp', agentSessionId: 'agent-1', command: 'gemini', cwd: '/w' },
      e: { kind: 'copilot' },
      f: { kind: 'future', agentSessionId: 'x' },
      g: { argv: ['./relative-is-the-daemons-call'] },
      h: { argv: [] }
    })).toEqual({
      a: { kind: 'argv', argv: ['nvim'], cwd: '/src' },
      b: { kind: 'argv', argv: pipesArgv, synthesized: true },
      c: { kind: 'copilot', agentSessionId: 'sdk-1', model: 'gpt-5', synthesized: true },
      d: { kind: 'acp', agentSessionId: 'agent-1', command: 'gemini', cwd: '/w' },
      g: { kind: 'argv', argv: ['./relative-is-the-daemons-call'] }
    });
    expect(parseResumeRecord(null)).toBeNull();
  });

  it('gives terminals only argv records', () => {
    expect(parseResumable({ a: { argv: ['htop'] }, c: { kind: 'copilot', agentSessionId: 'x' } }))
      .toEqual({ a: { argv: ['htop'] } });
  });
});

describe('which surface a record fits', () => {
  it('matches kinds, and a /claude chat only to a stream-json claude argv', () => {
    expect(recordFits('terminal', terminal)).toBe(true);
    expect(recordFits('claude', claudeChat)).toBe(true);
    expect(recordFits('claude', terminal)).toBe(false);
    expect(recordFits('copilot', copilot)).toBe(true);
    expect(recordFits('acp', copilot)).toBe(false);
    expect(recordFits('terminal', acp)).toBe(false);
    expect(recordFits('copilot', null)).toBe(false);
  });

  it('labels the button honestly', () => {
    expect(restartLabel('copilot', copilot)).toBe('Resume');
    expect(restartLabel('copilot', null)).toBe('Start over');
    expect(restartLabel('acp', copilot)).toBe('Start over');
  });
});

describe('a chat restart from its record', () => {
  it('claude: spawns the record argv as given, in its directory', () => {
    expect(chatInitFromRecord('claude', claudeChat, { args: ['--model', 'opus'] }))
      .toEqual({ args: ['--model', 'opus'], resumeArgv: pipesArgv, cwd: '/src' });
  });

  it('copilot: resumes the SDK id; the model the user picked wins over the recorded one', () => {
    expect(chatInitFromRecord('copilot', copilot, {})).toEqual({ resumeSessionId: 'sdk-1', model: 'gpt-5' });
    expect(chatInitFromRecord('copilot', copilot, { model: 'mine' })).toEqual({ resumeSessionId: 'sdk-1', model: 'mine' });
  });

  it('acp: session/load of the agent id, with the recorded agent and directory', () => {
    expect(chatInitFromRecord('acp', acp, { command: 'old', cwd: '/old' }))
      .toEqual({ command: 'gemini --experimental-acp', cwd: '/w', resumeAgentSessionId: 'agent-1' });
  });

  it('no record, or one that does not fit, starts over with the fresh init', () => {
    expect(chatRestart('claude', null, { args: ['--model', 'x'] }))
      .toEqual({ init: { args: ['--model', 'x'] }, label: 'Start over', resumes: false });
    expect(chatRestart('acp', copilot, { command: 'c' }).resumes).toBe(false);
    expect(chatRestart('acp', acp, {}).label).toBe('Resume');
  });
});

describe('resumeFromRecord / resumeRecords — the one path', () => {
  it('runs a terminal record as a fresh terminal, argv element by element', () => {
    const spawn = vi.fn(() => 'blk-1');
    expect(resumeFromRecord(terminal, { surface: 'terminal', spawn })).toEqual({ ok: true, executionId: 'blk-1' });
    expect(spawn).toHaveBeenCalledWith('claude --dangerously-skip-permissions --resume ' + ID, {
      command: 'claude', args: ['--dangerously-skip-permissions', '--resume', ID], cwd: '/src'
    });
  });

  it('reports nowhere to put it, and a record of the wrong kind, without running anything', () => {
    expect(resumeFromRecord(terminal, { surface: 'terminal', spawn: () => null })).toEqual({ ok: false, message: RESUME_NOWHERE });
    const restart = vi.fn();
    expect(resumeFromRecord(terminal, { surface: 'copilot', restart })).toEqual({ ok: false, message: RESUME_UNFIT });
    expect(restart).not.toHaveBeenCalled();
  });

  it('reopens a chat with the init built from its record', () => {
    const restart = vi.fn();
    expect(resumeFromRecord(acp, { surface: 'acp', restart, fresh: { sessionManagerId: 'sm-1' } })).toEqual({ ok: true });
    expect(restart).toHaveBeenCalledWith({ sessionManagerId: 'sm-1', resumeAgentSessionId: 'agent-1', command: 'gemini --experimental-acp', cwd: '/w' });
  });

  it('resumes many independently: one without a record does not stop the rest, nothing is retried', () => {
    const spawn = vi.fn(() => 'x');
    const restart = vi.fn();
    const targets: ResumeTarget[] = [
      { surface: 'terminal', spawn },
      { surface: 'terminal', spawn },
      { surface: 'copilot', restart }
    ];
    const results = resumeRecords([
      { record: terminal, target: targets[0] },
      { record: undefined, target: targets[1] },
      { record: copilot, target: targets[2] }
    ]);
    expect(results.map((r) => r.ok)).toEqual([true, false, true]);
    expect(spawn).toHaveBeenCalledTimes(1);
    expect(restart).toHaveBeenCalledTimes(1);
  });
});
