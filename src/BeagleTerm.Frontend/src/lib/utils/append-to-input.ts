/** `text` added to what is already at a prompt: after a space, so it is an argument of its own. */
export function appendToInput(current: string, text: string): string {
  if (!current) return text;
  return /\s$/.test(current) ? current + text : `${current} ${text}`;
}
