/** stdin-prompt.ts - Pure utilities for StdinPromptWidget */

export interface StdinPromptData {
  processId: string;
  promptText: string;
}

export interface PtyInputPayload {
  sessionId: string;
  input: string;
}

const DEFAULT_PROMPT_TEXT = 'Waiting for input';

/**
 * Extract and validate stdin prompt data from raw widget data.
 * Returns typed data with safe defaults for missing values.
 */
export function extractPromptData(data: Record<string, unknown>): StdinPromptData {
  const rawPromptText = (data.promptText as string) ?? '';
  return {
    processId: (data.processId as string) ?? '',
    promptText: rawPromptText || DEFAULT_PROMPT_TEXT,
  };
}

/**
 * Validate whether a submission can proceed.
 * Returns false if processId is missing or input is empty.
 */
export function canSubmit(processId: string, inputValue: string): boolean {
  return !!processId && inputValue.length > 0;
}

/**
 * Build the pty:input message payload for submission.
 * The input is automatically suffixed with a newline for terminal semantics.
 */
export function buildInputPayload(processId: string, inputValue: string): PtyInputPayload {
  return {
    sessionId: processId,
    input: inputValue + '\n',
  };
}

/**
 * Format the prompt text for display.
 * Ensures a non-empty string is always returned.
 */
export function getDisplayPrompt(promptText: string): string {
  const trimmed = promptText.trim();
  return trimmed || DEFAULT_PROMPT_TEXT;
}

/**
 * Check if the given prompt text is the default fallback.
 * Useful for UI state decisions (e.g., showing generic vs specific prompts).
 */
export function isDefaultPrompt(promptText: string): boolean {
  return promptText === DEFAULT_PROMPT_TEXT;
}
