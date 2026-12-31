/** tests/Statewalk/models/window/opencode-requests.kdl against the window's own chat; this plays the session server. */
import { openOpencodeChat, settings, STOP_SILENCE_MS } from '../opencode-chat';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'an-opencode-turn-with-two-tools-to-run';

export function start(host: ScenarioHost): Scenario {
  const chat = openOpencodeChat(host);
  chat.created();
  chat.ask('the prompt');
  const { session, kept } = chat;
  const asked = new Set<string>();
  /** Answered by the host: open when the user pressed Stop (AcpService.Abort), or when opencode ended its tool call. */
  const released = new Set<string>();
  let write = 'None';

  const onScreen = (id: string) => kept.pendingPermission?.requestId === id;

  return {
    perform(action, instance) {
      switch (action) {
        case 'asks':
        case 'asksStopped':
        case 'asksBehind':
        case 'asksLate':
          asked.add(instance);
          chat.asksFor(instance, `run ${instance}`);
          return true;
        case 'allow':
        case 'refuse':
          if (!onScreen(instance)) throw new Error(`${instance} is not on screen`);
          chat.prompts.respondPermission(action === 'allow' ? 'once' : 'reject');
          return true;
        case 'stop':
          for (const id of asked) if (!chat.answerTo(id)) released.add(id);
          chat.stop.stop();
          return true;
        case 'staysSilent': host.passTime(STOP_SILENCE_MS); return true;
        case 'ends': chat.ends('completed'); return true;
        case 'endsStopped':
          // opencode ends its open calls before the turn, and the host answers what is still asked about them (SettleRequestsOf).
          for (const id of asked) {
            if (chat.answerTo(id) || released.has(id)) continue;
            released.add(id);
            chat.hear('acp:permissionResolved', { requestId: id, cancelled: true });
          }
          chat.ends('stopped');
          return true;
        case 'pick': chat.change('mode', 'plan'); return true;
        case 'applies': chat.hear('acp:configOptions', { options: settings('one', 'plan') }); return true;
        case 'handsOver': write = 'Open'; return true;
        case 'written': write = 'Done'; return true;
        default: return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'turn':
          if (session.isProcessing) return chat.sentLast('acp:abort') ? 'Stopping' : 'Running';
          return session.turnAbandoned ? 'LetGo' : 'Over';
        case 'first':
        case 'second': {
          if (!asked.has(instance)) return 'Waiting';
          const answer = chat.answerTo(instance);
          if (answer) return answer.cancelled ? 'Declined' : answer.optionId === 'once' ? 'Allowed' : 'Refused';
          if (released.has(instance)) return onScreen(instance) === session.isProcessing ? 'Released' : 'released, and on screen after the turn';
          return onScreen(instance) ? 'Shown' : kept.pendingPermission ? 'Behind' : 'Unanswered';
        }
        case 'setting':
          if (kept.configOptions.find((o) => o.id === 'mode')?.currentValue === 'plan') return 'Applied';
          return chat.sentLast('acp:setConfigOption') ? 'Open' : 'Unchanged';
        case 'write': return write;
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
