/**
 * A message its host refused goes back where it was typed. The refusal can take seconds and the composer stayed
 * open meanwhile, so it goes above what was typed since: neither is lost.
 */
export function putBackUnsent(composer: { inputValue: string }, message: string): void {
  composer.inputValue = composer.inputValue.trim() ? `${message}\n\n${composer.inputValue}` : message;
}
