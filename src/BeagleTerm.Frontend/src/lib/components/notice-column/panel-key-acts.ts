/** What the keys of the window's one panel do (NoticeColumn); which key is for what is `utils/panel-keys.ts`. */
import type { Post } from '$lib/stores/posts.svelte';
import type { createQuestionHold } from '$lib/utils/question-hold.svelte';
import { matchPanelKey, isTextField, isOption, optionsIn, pickOptionN, moveOption, confirmQuestion } from '$lib/utils/panel-keys';

interface ShownItem {
  /** Undefined: what is shown is no post. */
  post: Post | undefined;
  /** It puts a question. */
  asking: boolean;
  dismissible: boolean;
  hold: ReturnType<typeof createQuestionHold>;
}

interface PanelKeyActs {
  close(): void;
  dismiss(): void;
  skip(): void;
  markRead(): void;
  step(to: 'next' | 'prev' | 'first' | 'last'): void;
  help(): void;
}

/** Does what the key is for, on what the panel shows; a key that is for nothing here goes on. */
export function actOnPanelKey(event: KeyboardEvent, columnEl: HTMLElement, { post, asking, dismissible, hold }: ShownItem, acts: PanelKeyActs): void {
  if (event.defaultPrevented) return;
  const active = document.activeElement;
  const onOption = isOption(columnEl, active);
  const action = matchPanelKey(event, {
    kind: asking ? 'question' : 'update',
    inText: isTextField(active),
    onOption,
    dismissible
  });
  if (!action) return;
  if (hold.blocksKey(event, action.type, onOption)) {
    event.preventDefault();
    event.stopPropagation();
    return;
  }
  const multiple = !!post?.question?.multiple;
  let handled = true;
  switch (action.type) {
    case 'close':
      acts.close();
      break;
    case 'dismiss':
      acts.dismiss();
      break;
    case 'skip':
      acts.skip();
      break;
    case 'mark-read':
      acts.markRead();
      break;
    case 'next':
    case 'prev':
    case 'first':
    case 'last':
      acts.step(action.type);
      break;
    case 'pick':
      handled = pickOptionN(columnEl, action.n, multiple);
      break;
    case 'option-next':
      moveOption(columnEl, active, 1);
      break;
    case 'option-prev':
      moveOption(columnEl, active, -1);
      break;
    case 'help':
      acts.help();
      break;
    case 'submit-text': {
      const send = columnEl.querySelector<HTMLElement>('[data-testid="post-send"]');
      handled = !!send && !(send as HTMLButtonElement).disabled;
      if (handled) send!.click();
      break;
    }
    case 'confirm': {
      if (active instanceof HTMLButtonElement && !isOption(columnEl, active)) {
        handled = false;
        break;
      }
      if (asking && !post) {
        // On an option Enter is the option's own. An interview is answered with its own buttons and Ctrl+Enter:
        // its first button can be "Looks right", or an option the user did not choose.
        if (active instanceof HTMLButtonElement || columnEl.querySelector('[data-testid="interview"]')) {
          handled = false;
          break;
        }
        // Its first button; never a tool of its page, nor what puts it away.
        const go = [...columnEl.querySelectorAll<HTMLElement>('.item button:not([disabled])')]
          .find((b) => !b.closest('[data-answers-nothing], [data-testid="notice-column-dismiss"]'));
        handled = !!go;
        go?.click();
      } else if (asking) {
        const recommended = optionsIn(columnEl).find((o) => o.querySelector('.rec')) ?? null;
        handled = confirmQuestion(columnEl, active, columnEl.querySelector<HTMLElement>('[data-testid="post-send"]'), { multiple, recommended })
          || isOption(columnEl, active);
      } else {
        // A notice: its first action, else its page.
        // A question that was put away takes its answer from the button itself, not from the panel's key; so does an interview.
        const act = post?.answerable ? null : columnEl.querySelector<HTMLElement>('.acts button:not(.link):not([data-interview-act]):not([disabled])');
        handled = !!act;
        act?.click();
      }
      break;
    }
  }
  if (handled) {
    event.preventDefault();
    event.stopPropagation();
  }
}
