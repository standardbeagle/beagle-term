/**
 * Whether the problem-report form is open. One flag in one place, so the slash command, the
 * Settings button and anything later can open it without threading a callback through the tree.
 */
let open = $state(false);

export const reportDialog = {
  get open() { return open; },
  show() { open = true; },
  hide() { open = false; },
};
