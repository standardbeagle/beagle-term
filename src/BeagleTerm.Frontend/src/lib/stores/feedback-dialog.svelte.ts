/**
 * Whether the Send feedback form is open, and the text it opens with (`beaglectl feedback <text>`).
 * One flag in one place, like `reportDialog`, so Settings, the slash command and the CLI open the
 * same form.
 */
let open = $state(false);
let initialText = $state('');

export const feedbackDialog = {
  get open() { return open; },
  get initialText() { return initialText; },
  show(text = '') { initialText = text.slice(0, 4000); open = true; },
  hide() { open = false; initialText = ''; },
};
