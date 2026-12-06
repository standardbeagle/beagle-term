/**
 * THE restart/restore path for anything a daemon restart (or replacement) took: a terminal, a /claude
 * chat, a Copilot chat, an ACP chat. Each is started again from its **resume record** — the daemon's
 * answer to "how is this brought back" (`ProgramResumeStore`, docs/guides/ai-cli-hooks.md):
 *
 * - a program's own OSC 7577 report (an argv; e.g. claude's SessionStart hook, nvim),
 * - or a record the daemon synthesised from what it knew (`claude … --resume <id>` from a /claude chat's
 *   init message or an argv that named its conversation; a Copilot or ACP chat's provider id).
 *
 * The per-agent code paths no longer decide how to resume; they PRODUCE records (in the daemon) and this
 * module CONSUMES them. A surface with no record starts over — the fallbacks are unchanged: a provider
 * that refuses the resume starts a fresh session, and a recovered chat's replayed transcript stays above.
 *
 * Rules, from the spec: argv elements are single arguments, never shell text; nothing runs without the
 * user's click (or an explicit flow the user started, such as replace → continue); a resume is never
 * retried; the record belongs to the new process (the daemon tracks it from there).
 *
 * Entry points:
 * - {@link resumeFromRecord} — one record into one target.
 * - {@link resumeRecords} — "resume these records into these tiles": each item independently, in order,
 *   every outcome returned. What a drain → replace → continue flow calls. A record from a daemon that was
 *   REPLACED is resumed exactly like one from a daemon that restarted: the record lives on the host, the
 *   replacement daemon answers it, and nothing here asks which happened.
 * - {@link chatRestart} — what a chat's Restart/Resume button carries and says.
 */

import type { AiChatInit } from './ai-chat.svelte';
import {
  programIndex, programName, resumeLabel,
  type RestartResult, type ResumeRecord
} from '$lib/utils/process-resume';

export type ResumeSurface = 'terminal' | 'claude' | 'copilot' | 'acp';

export type ResumeTarget =
  | {
      surface: 'terminal';
      /**
       * Starts the argv as a fresh terminal where the lost one was (an inline block under its owner, or a
       * tile). Returns the new block/process id, or null when there is nowhere to put it.
       */
      spawn(label: string, info: { command: string; args: string[]; cwd?: string }): string | null;
    }
  | {
      surface: 'claude' | 'copilot' | 'acp';
      /** Reopens the chat with this init (the overlay stack's `restartChat`). */
      restart(init: AiChatInit): void;
      /** What a fresh start of this chat would carry (session manager, flags, model, agent command). */
      fresh?: AiChatInit;
    };

export const RESUME_NOWHERE = 'Not resumed: the tab this belonged to is no longer open.';
export const RESUME_UNFIT = 'Not resumed: the saved resume record does not fit this kind of session.';

/** A /claude chat's record: claude, speaking stream-json (the pipes protocol the chat parses). */
function isClaudeChatArgv(argv: readonly string[]): boolean {
  const at = programIndex(argv);
  return at >= 0 && programName(argv[at]) === 'claude' && argv.includes('stream-json');
}

/** Whether `record` is one `surface` can run. A record of another kind is no record for it. */
export function recordFits(surface: ResumeSurface, record: ResumeRecord | null | undefined): record is ResumeRecord {
  if (!record) return false;
  switch (surface) {
    case 'terminal': return record.kind === 'argv';
    case 'claude': return record.kind === 'argv' && isClaudeChatArgv(record.argv);
    case 'copilot': return record.kind === 'copilot';
    case 'acp': return record.kind === 'acp';
  }
}

/** The honest name of the button: Resume when a record carries the work on, Start over when none does. */
export function restartLabel(surface: ResumeSurface, record: ResumeRecord | null | undefined): 'Resume' | 'Start over' {
  return recordFits(surface, record) ? 'Resume' : 'Start over';
}

/**
 * The init a chat reopens with to resume `record`, or null when the record does not fit. `fresh` is what
 * a fresh start would carry; the record overrides only what it decides.
 */
export function chatInitFromRecord(
  surface: 'claude' | 'copilot' | 'acp', record: ResumeRecord | null | undefined, fresh: AiChatInit = {}
): AiChatInit | null {
  if (!recordFits(surface, record)) return null;
  switch (record.kind) {
    case 'argv':
      // Spawned as given: the record already holds the protocol flags, the user's flags and --resume.
      return { ...fresh, resumeArgv: [...record.argv], ...(record.cwd ? { cwd: record.cwd } : {}) };
    case 'copilot':
      return { ...fresh, resumeSessionId: record.agentSessionId, ...(fresh.model ? {} : record.model ? { model: record.model } : {}) };
    case 'acp':
      return {
        ...fresh,
        resumeAgentSessionId: record.agentSessionId,
        ...(record.command ? { command: record.command } : {}),
        ...(record.cwd ? { cwd: record.cwd } : {})
      };
  }
}

/** What a chat's restart button carries and says: the record's resume when there is one, else a fresh start. */
export function chatRestart(
  surface: 'claude' | 'copilot' | 'acp', record: ResumeRecord | null | undefined, fresh: AiChatInit
): { init: AiChatInit; label: 'Resume' | 'Start over'; resumes: boolean } {
  const resumed = chatInitFromRecord(surface, record, fresh);
  return resumed
    ? { init: resumed, label: 'Resume', resumes: true }
    : { init: fresh, label: 'Start over', resumes: false };
}

/** One record into one target. Never retried; the outcome says what happened. */
export function resumeFromRecord(record: ResumeRecord, target: ResumeTarget): RestartResult {
  if (!recordFits(target.surface, record)) return { ok: false, message: RESUME_UNFIT };
  if (target.surface === 'terminal') {
    if (record.kind !== 'argv') return { ok: false, message: RESUME_UNFIT };
    const id = target.spawn(resumeLabel(record), {
      command: record.argv[0],
      args: record.argv.slice(1),
      ...(record.cwd ? { cwd: record.cwd } : {})
    });
    // The new block: a flow that resumed it (replace → continue) marks it continued.
    return id ? { ok: true, executionId: id } : { ok: false, message: RESUME_NOWHERE };
  }
  const init = chatInitFromRecord(target.surface, record, target.fresh);
  if (!init) return { ok: false, message: RESUME_UNFIT };
  target.restart(init);
  return { ok: true };
}

/**
 * Resume these records into these targets. Each item is independent: one that has no record, or whose
 * record does not fit, is reported and the rest go on. Nothing is retried.
 */
export function resumeRecords(
  items: ReadonlyArray<{ record: ResumeRecord | null | undefined; target: ResumeTarget }>
): RestartResult[] {
  return items.map(({ record, target }) =>
    record ? resumeFromRecord(record, target) : { ok: false, message: 'Not resumed: no resume record was kept for it.' });
}
