/**
 * tests/Statewalk/models/window/claude-code-session.kdl against the parts of a /claude chat. This plays the host, which starts
 * Claude when the chat asks for it, and Claude.
 */
import { freshConversationNotice } from '$lib/utils/auto-resume';
import { CLAUDE_STREAM_JSON_ARGS } from '$lib/utils/claude-pty';
import { answerTo, becomesReady, begins, claudeChat, claudeResult, claudeSays, type ClaudeRecord } from '../claude-chat-parts';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-claude-chat-opened-with-a-prompt';

const PROMPT = 'the first prompt';
const SIGNED_OUT = 'Not logged in · Please run /login';
/** Longer than the chat waits for a Claude that says nothing. */
const SILENCE_MS = 46_000;

interface Setting { asks: string; old: string; next: string; shown(): string; choose(value: string): void; real: string; pending: ClaudeRecord | null }

export function start(host: ScenarioHost): Scenario {
  const chat = claudeChat(host);
  let program = 'NotStarted';
  let resumes = false;
  let refused = false;
  let taken = false;
  let prompt: 'Held' | 'Sent' | 'Answered' | 'SignedOut' = 'Held';
  let askedAgain = 0;
  let messages = 0;

  const controls = () => chat.parts.controls;
  const settings: Record<string, Setting> = {
    mode: { asks: 'set_permission_mode', old: 'default', next: 'plan', real: 'default', pending: null,
      shown: () => controls().cliPermissionMode ?? 'default', choose: (value) => controls().choosePermissionMode(value) },
    model: { asks: 'set_model', old: 'default', next: 'other', real: 'default', pending: null,
      shown: () => controls().modelChoice?.value ?? 'default', choose: (value) => controls().chooseModel(value) }
  };
  const ends = (how: typeof prompt, ...records: ClaudeRecord[]) => { prompt = how; chat.says(...records); };
  const answer = (setting: Setting, ok: boolean) => {
    const request = setting.pending!;
    setting.pending = null;
    if (ok) setting.real = setting.next;
    chat.says(answerTo(request, setting === settings.model ? { model: 'claude-other' } : { mode: setting.next }, ok ? undefined : 'No.'));
  };

  const actions: Record<string, (instance: string) => void> = {
    startNew() { program = 'Starting'; chat.show({ initialPrompt: PROMPT }); },
    startResuming() {
      program = 'Starting';
      resumes = true;
      chat.show({ initialPrompt: PROMPT, resumeArgv: ['claude', ...CLAUDE_STREAM_JSON_ARGS, '--resume', 'conversation-1'] });
    },
    answers() { program = 'Ready'; taken = resumes && !refused; prompt = 'Sent'; becomesReady(chat); },
    saysNothing() { program = 'Quiet'; host.passTime(SILENCE_MS); },
    retry() {
      program = 'Starting';
      const failure = chat.parts.link.reattachFailure;
      if (!failure) throw new Error('the chat offers no Retry');
      failure.onRetry();
    },
    exitsRefused() { program = 'Starting'; refused = true; chat.exits({ exitCode: 1 }); },
    announces() { chat.says(begins({ model: settings.model.real === 'other' ? 'claude-other' : 'claude-one', permissionMode: settings.mode.real })); },
    answered() { ends('Answered', claudeSays(`m${++messages}`, { type: 'text', text: 'Yes.' }), claudeResult()); },
    notSignedIn() {
      ends('SignedOut', claudeSays(`m${++messages}`, { type: 'text', text: SIGNED_OUT }, { error: 'authentication_failed' }),
        claudeResult({ is_error: true, terminal_reason: 'api_error', result: SIGNED_OUT }));
    },
    askAgain() { prompt = 'Sent'; askedAgain++; chat.sends(PROMPT); },
    choose(instance) {
      const setting = settings[instance];
      setting.choose(setting.next);
      setting.pending = chat.asked(setting.asks).at(-1) ?? null;
      if (!setting.pending) throw new Error(`the chat did not ask for the ${instance}`);
    },
    accepts(instance) { answer(settings[instance], true); },
    changesItself(instance) {
      settings[instance].real = settings[instance].old;
      chat.says({ type: 'system', subtype: 'status', status: null, permissionMode: settings[instance].old });
    },
    refuses(instance) {
      if (instance !== 'program') return answer(settings[instance], false);
      program = 'Refusing';
      chat.says(claudeResult({
        subtype: 'error_during_execution', is_error: true, startup_failure_reason: 'resume_target_not_found',
        errors: ['No conversation found with session ID: conversation-1'], usage: { input_tokens: 0, output_tokens: 0 }
      }));
    }
  };

  /** Whether the Claude that runs now was started to go on with the earlier conversation. */
  const asksToResume = () => chat.starts.at(-1)?.args.includes('--resume') ?? false;

  return {
    perform(action, instance) {
      const act = actions[action];
      act?.(instance);
      return act !== undefined;
    },
    observe(instance) {
      // The host's answer to a start belongs to the step that asked for it. It cannot be given within that step: the first
      // message of a page waits for the app's key.
      if (program !== 'NotStarted') chat.answerStarts();
      switch (instance) {
        case 'program': {
          if (program === 'NotStarted') return chat.starts.length === 0 ? program : 'started by itself';
          const offers = chat.parts.link.reattachFailure !== null;
          const takesPrompts = program === 'Ready';
          if (offers !== (program === 'Quiet')) return `${program}, and the chat ${offers ? 'offers' : 'does not offer'} to try again`;
          return !takesPrompts || chat.session.isConnected ? program : 'Ready, and the chat takes no prompt';
        }
        case 'conversation': {
          if (program === 'NotStarted') return 'None';
          if (!resumes) return asksToResume() ? 'asked for one nobody named' : 'New';
          if (!refused) return !asksToResume() ? 'a new conversation in place of the earlier one' : taken ? 'TakenUp' : 'AskedFor';
          if (asksToResume()) return 'asked for the lost conversation again';
          return chat.notes().includes(freshConversationNotice('Claude')) ? 'Lost' : 'LostUnsaid';
        }
        case 'prompt': {
          const sent = chat.prompts().length;
          if (prompt === 'Held') return sent === 0 ? 'Held' : 'sent before Claude was ready';
          if (sent !== 1 + askedAgain) return sent === 0 ? 'never sent' : 'SentAgain';
          if (prompt !== 'SignedOut') return prompt;
          return chat.session.messages.some((m) => m.role === 'assistant' && m.content === SIGNED_OUT) && chat.notes().includes('This turn failed.')
            ? 'SignedOut' : 'signed out, and the chat does not say so';
        }
        case 'mode':
        case 'model': {
          if (program === 'NotStarted') return 'Old';
          const { old, real, pending, shown } = settings[instance];
          // What is shown until then is either: a turn that begins now still reports the old one.
          if (pending) return 'Asked';
          return shown() !== real ? 'Wrong' : real === old ? 'Old' : 'New';
        }
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
