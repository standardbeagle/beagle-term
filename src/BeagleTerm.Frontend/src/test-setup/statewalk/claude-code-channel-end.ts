/**
 * tests/Statewalk/models/window/claude-code-channel-end.kdl against the parts of a /claude chat. This plays Claude and the host,
 * which keeps what Claude wrote and sends it to a chat that attaches.
 */
import type { ToolCallEntry } from '$lib/stores/ai-chat.svelte';
import { begins, claudeResult, claudeSays, toolRequest, toolResult, whenReady } from '../claude-chat-parts';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-claude-chat-in-the-middle-of-a-turn';

const INPUT = { command: 'ls' };

export function start(host: ScenarioHost): Scenario {
  const ready = whenReady(host, (chat) => {
    chat.sends('a prompt');
    chat.says(begins(), claudeSays('m1', { type: 'text', text: 'I will look.' }), claudeSays('m1', { type: 'tool_use', id: 'call-running', name: 'Read', input: { file_path: '/x' } }));
  });
  let program: 'Alive' | 'InputClosed' | 'Exited' | 'Killed' = 'Alive';
  let channel: 'Attached' | 'Lost' | 'ReadingBack' = 'Attached';
  let turnOver = false;
  let request: 'None' | 'Open' | 'Answered' | 'Settled' = 'None';

  const actions: Record<string, () => void> = {
    // Nothing tells the chat: it is what Claude does next that does.
    closeInput() { program = 'InputClosed'; },
    exits() { program = 'Exited'; ready().exits({ exitCode: 0 }); },
    killed() { program = 'Killed'; ready().exits({ exitCode: 143 }); },
    lost() { channel = 'Lost'; ready().leaves(); },
    attach() { channel = 'ReadingBack'; ready().attaches(!turnOver); },
    readBack() { channel = 'Attached'; ready().readBack(); },
    ends() { turnOver = true; ready().says(toolResult('call-running'), claudeResult()); },
    asks() { request = 'Open'; ready().says(claudeSays('m2', { type: 'tool_use', id: 'call-r1', name: 'Bash', input: INPUT }), toolRequest('r1', 'Bash', INPUT)); },
    allow() { request = 'Answered'; ready().parts.prompts.sendPermissionResponse({ allow: true }); },
    returns() { request = 'Settled'; ready().says(toolResult('call-r1')); },
    failsUnanswered() { request = 'Settled'; ready().says(toolResult('call-r1', true)); }
  };

  return {
    perform(action) {
      ready();
      actions[action]?.();
      return action in actions;
    },
    observe(instance) {
      const chat = ready();
      const { session } = chat;
      const gone = program === 'Exited' || program === 'Killed';
      const asks = chat.shown() === 'r1';
      switch (instance) {
        case 'program':
          if (!gone) return session.status.startsWith('Exited') ? 'running, and the chat says that it exited' : program;
          return session.status === `Exited (${program === 'Exited' ? 0 : 143})` ? program : `gone, and the chat says '${session.status}'`;
        case 'channel':
          return channel !== 'Attached' || gone || (session.isConnected && !chat.parts.link.replaying) ? channel : 'attached, and the chat does not read it';
        case 'turn': {
          if (turnOver) return channel === 'Attached' && session.isProcessing ? 'over, and the chat says that it works' : 'Over';
          const call = session.messages.find((m): m is ToolCallEntry => m.role === 'tool' && m.id === 'call-running');
          if (gone) return session.isProcessing || call?.state === 'running' ? 'LooksRunning' : call?.state === 'interrupted' ? 'CutOff' : 'gone, and nothing says that it was cut off';
          return channel !== 'Attached' || session.isProcessing ? 'Running' : 'running, and the chat is at rest';
        }
        case 'request':
          if (request === 'None') return asks ? 'asked by nobody' : 'None';
          if (request === 'Settled') return asks ? 'AskedAgain' : 'Settled';
          if (gone) return asks ? 'LeftOpen' : 'Gone';
          if (request === 'Answered') return chat.answersTo('r1').length === 1 ? 'Answered' : 'answered, and Claude was not told';
          return asks || channel !== 'Attached' ? 'Open' : 'open, and the chat does not show it';
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
