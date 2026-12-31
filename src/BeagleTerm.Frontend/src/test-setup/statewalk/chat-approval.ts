/**
 * tests/Statewalk/models/window/chat-approval.kdl against a real chat (claude-chat-parts.ts), the real comparison with the file and
 * the card's own keyboard rules (approval-keyboard.ts). This plays Claude, the host that reads the file, and the user's keys; the
 * card is drawn with bare elements, and does with an answer what ApprovalCard.svelte does.
 */
import { cardKey, keyboardOf, type CardKeyboard } from '$lib/utils/approval-keyboard';
import type { FileReadReply } from '$lib/utils/editor-file';
import { proposedChange, type ProposedChange } from '$lib/utils/proposed-change';
import type { RpcOutcome } from '$lib/stores/rpc';
import { claudeSays, toolRequest, toolResult, whenReady } from '../claude-chat-parts';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-chat-that-asks-to-edit-a-file';

const EDIT = { file_path: '/w/a.txt', old_string: 'two', new_string: 'TWO' };
const REASON = 'use three';

export function start(host: ScenarioHost): Scenario {
  const ready = whenReady(host, (chat) => {
    chat.sends('a prompt');
    chat.says(claudeSays('m1', { type: 'tool_use', id: 'call-r1', name: 'Edit', input: EDIT }), toolRequest('r1', 'Edit', EDIT));
    show();
  });

  let change: ProposedChange | null = null;
  let read!: (reply: RpcOutcome<FileReadReply>) => void;
  let keyboard: CardKeyboard | null = null;
  let withdrawn = false;
  let chosen = false;
  let downKey: string | null = null;

  const chatRoot = document.createElement('div');
  const card = document.createElement('div');
  const reason = document.createElement('textarea');
  const messageBox = document.createElement('textarea');
  card.tabIndex = -1;
  chatRoot.tabIndex = -1;

  function show() {
    document.body.replaceChildren(chatRoot);
    chatRoot.append(card, messageBox);
    keyboard = keyboardOf(card, chatRoot, () => messageBox);
    messageBox.focus();
    void proposedChange({ tool: 'Edit', input: EDIT, path: EDIT.file_path }, () => new Promise((resolve) => { read = resolve; }))
      .then((is) => { change = is; });
  }

  card.addEventListener('keydown', (e) => {
    const key = cardKey(e);
    if (key === 'deny') answer({ allow: false });
    else if (key === 'deny-with-reason') { if (reason.value) answer({ allow: false, reason: reason.value }); }
    else if (key?.choice === 1) answer({ allow: true });
  });

  const answer = (is: { allow: true } | { allow: false; reason?: string }) => ready().parts.prompts.sendPermissionResponse(is);

  /** The card goes when the chat no longer shows the request. */
  function redraw() {
    if (!keyboard || ready().shown() === 'r1') return;
    const own = keyboard;
    keyboard = null;
    card.remove();
    own.giveBack(!withdrawn);
  }

  function keyDown(key: string) {
    downKey = key;
    document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
    redraw();
  }
  function keyUp() {
    if (!downKey) return;
    (document.activeElement ?? document.body).dispatchEvent(new KeyboardEvent('keyup', { key: downKey, bubbles: true }));
    downKey = null;
  }

  const actions: Record<string, () => void> = {
    readAsClaudeKnowsIt() { read({ ok: true, value: { content: 'one\ntwo\n', isNew: false } as FileReadReply }); },
    readChanged() { read({ ok: true, value: { content: 'one\n2\n', isNew: false } as FileReadReply }); },
    reach() { keyboard!.take(); },
    explain() { card.append(reason); reason.focus(); },
    leave() { messageBox.focus(); },
    typesInAField() {
      for (const key of ['1', 'Enter']) { keyDown(key); keyUp(); }
    },
    approve() { chosen = true; keyDown('1'); },
    deny() { keyDown('Escape'); },
    denyWithReason() { reason.value = REASON; keyDown('Enter'); },
    withdraw() {
      withdrawn = true;
      ready().says(toolResult('call-r1'));
      redraw();
    },
    letGo: keyUp
  };

  return {
    perform(action) {
      ready();
      actions[action]?.();
      return action in actions;
    },
    observe(instance) {
      const chat = ready();
      const told = chat.answersTo('r1').map((r) => r.response.response);
      switch (instance) {
        case 'change':
          if (!change) return 'Reading';
          return !change.shown ? 'Refused' : change.rows.some((r) => r.kind === 'removed' && r.text === 'two' && r.before === 2) ? 'Shown' : 'Guessed';
        case 'card':
          if (told.length > 1) return `answered ${told.length} times`;
          if (chat.shown() === 'r1') return told.length ? 'open, and answered' : 'Open';
          if (withdrawn) return told.length ? 'withdrawn, and answered' : 'Withdrawn';
          if (told[0]?.behavior === 'allow') return 'Approved';
          if (told[0]?.behavior !== 'deny') return 'gone without an answer';
          return String(told[0].message).includes(REASON) ? 'DeniedWithReason' : 'Denied';
        case 'keyboard':
          if (document.activeElement === messageBox) return downKey ? 'InMessageBoxStillDown' : 'InMessageBox';
          if (document.activeElement === card) return 'OnCard';
          if (document.activeElement === reason) return 'InReason';
          if (document.activeElement === chatRoot) return 'OnChat';
          return downKey ? 'StillDown' : 'Nowhere';
        case 'stray': return told[0]?.behavior === 'allow' && !chosen ? 'Approved' : 'None';
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
