/** tests/Statewalk/models/window/copilot-cli-session.kdl against the window's own chat (statewalk-copilot-chat.ts). */
import { openCopilotChat, type CopilotChat } from '../statewalk-copilot-chat';
import type { Scenario, ScenarioHost } from './scenarios';

const WARNING = 'Warning: some skills exceeded the skill prompt budget.';
const REFUSAL = "Invalid modelId 'nope': not one of this session's models.";
const SAVED = ['the saved question', 'the saved answer'];
const PICKS: Record<string, string> = { Plan: 'plan', Autopilot: 'autopilot', Agent: 'agent', Model: 'nope' };
const mode = (name: string) => `https://agentclientprotocol.com/protocol/session-modes#${name}`;

export const fixture = 'a-copilot-chat-that-opens';

export function start(host: ScenarioHost): Scenario {
  let chat: CopilotChat | null = null;
  let agent = 'Started', past = 'None', warned = false, turn = 'Idle', pick = 'None';
  /** The mode Copilot is in. */
  let taken = 'agent';

  const shows = (text: string) => chat!.session.messages.filter((m) => 'content' in m && m.content.includes(text)).length;
  const open = () => agent === 'Open';

  function warn() {
    warned = true;
    chat!.copilot.says(WARNING);
  }

  function observeChat(): string {
    if (!chat) return 'Unopened';
    const { session, kept } = chat;
    if (kept.signedOut) return session.isProcessing ? 'SignedOut, at work' : 'SignedOut';
    if (!session.isConnected) return 'Starting';
    return session.isProcessing ? 'Working' : 'Ready';
  }

  function observePast(): string {
    if (past === 'Replayed' && open()) return SAVED.every((line) => shows(line) === 1) ? 'Replayed' : 'the saved conversation is not in the chat';
    if (past === 'Refused' && open()) return chat!.session.messages.some((m) => m.role === 'system') ? 'Forgotten' : 'Pretended';
    return past;
  }

  function observeNotice(): string {
    if (!warned) return 'Unsaid';
    if (!open()) return 'Held';
    return shows(WARNING) === 1 ? 'Shown' : shows(WARNING) === 0 ? 'Lost' : 'shown more than once';
  }

  function observeMode(): string {
    const shown = chat?.kept.configOptions.find((o) => o.id === 'mode')?.currentValue;
    if (open() && shown !== mode(taken)) return 'Assumed';
    return taken[0].toUpperCase() + taken.slice(1);
  }

  return {
    perform(action) {
      switch (action) {
        case 'openNew': chat = openCopilotChat(host); return true;
        case 'resume': chat = openCopilotChat(host, 'saved-session'); past = 'Wanted'; return true;
        case 'answersInitialize': agent = 'Initialized'; return true;
        case 'asksNew': agent = 'Creating'; return true;
        case 'asksLoad': agent = 'Loading'; return true;
        case 'refusesSignedOut': agent = 'SignedOut'; chat!.copilot.refusesSignedOut(); return true;
        case 'loadUnknown': agent = 'Creating'; past = 'Refused'; return true;
        case 'replays':
          past = 'Replayed';
          chat!.copilot.update({ sessionUpdate: 'user_message_chunk', content: { type: 'text', text: SAVED[0] } });
          chat!.copilot.says(SAVED[1]);
          return true;
        case 'warnsEarly':
        case 'warns': warn(); return true;
        case 'opens':
        case 'loads':
          agent = 'Open';
          chat!.copilot.opens(past === 'None' ? {} : { contextRestored: past === 'Replayed' });
          chat!.copilot.options(mode(taken));
          if (past === 'Replayed') chat!.copilot.idle();
          return true;
        case 'describesItself':
          chat!.copilot.update({ sessionUpdate: 'available_commands_update', availableCommands: [] });
          chat!.copilot.update({ sessionUpdate: 'config_option_update', configOptions: [] });
          chat!.copilot.options(mode(taken));
          chat!.copilot.update({ sessionUpdate: 'session_info_update', title: 'a title' });
          chat!.copilot.update({ sessionUpdate: 'usage_update', used: 1, size: 100 });
          return true;
        case 'asks': turn = 'Running'; chat!.ask('hello'); return true;
        case 'ends': turn = 'Idle'; chat!.copilot.ends(); return true;
        case 'refuses': pick = 'None'; chat!.copilot.error(REFUSAL); return true;
        case 'takesModel': pick = 'None'; chat!.copilot.options(mode(taken)); return true;
      }
      const [, act, what] = /^(pick|takes)(\w+)$/.exec(action) ?? [];
      if (act === 'pick') {
        pick = `For${what}`;
        chat!.pickOption(what === 'Model' ? 'model' : 'mode', what === 'Model' ? PICKS[what] : mode(PICKS[what]));
        return true;
      }
      if (act === 'takes') {
        pick = 'None';
        taken = PICKS[what];
        chat!.copilot.update({ sessionUpdate: 'current_mode_update', currentModeId: mode(taken) });
        chat!.copilot.options(mode(taken));
        return true;
      }
      return false;
    },
    observe(instance) {
      switch (instance) {
        case 'chat': return observeChat();
        case 'agent': return agent;
        case 'past': return observePast();
        case 'notice': return observeNotice();
        case 'turn': return turn;
        case 'mode': return observeMode();
        case 'pick': return pick;
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
