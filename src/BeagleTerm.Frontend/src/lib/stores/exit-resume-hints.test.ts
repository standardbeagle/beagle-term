import { describe, it, expect, beforeEach } from 'vitest';
import {
  MAX_EXIT_RESUME_HINTS, exitResumeHint, noteExitScreen, resetExitResumeHints, resumeArgvOnScreen
} from './exit-resume-hints.svelte';

const ID = '19498993-bda9-47f9-9b6b-f9fba940e230';

describe('resumeArgvOnScreen', () => {
  it('reads claude\'s own resume line, from the program on', () => {
    expect(resumeArgvOnScreen(`Resume this session with: claude --dangerously-skip-permissions --resume ${ID}`))
      .toEqual(['claude', '--dangerously-skip-permissions', '--resume', ID]);
  });

  it('takes the last such line', () => {
    const other = '00000000-0000-4000-8000-000000000000';
    expect(resumeArgvOnScreen(`claude --resume ${other}\nok\nclaude -r ${ID}`)).toEqual(['claude', '-r', ID]);
  });

  it('refuses a line that names no single conversation', () => {
    expect(resumeArgvOnScreen('claude --continue')).toBeNull();
    expect(resumeArgvOnScreen('claude --resume')).toBeNull();
    expect(resumeArgvOnScreen('use --resume to pick a session')).toBeNull();
    expect(resumeArgvOnScreen('')).toBeNull();
  });
});

describe('noteExitScreen', () => {
  beforeEach(() => resetExitResumeHints());

  it('keeps a hint per block, and nothing for a screen without one', () => {
    noteExitScreen('e1', `claude --resume ${ID}`);
    noteExitScreen('e2', 'bye');
    expect(exitResumeHint('e1')).toEqual(['claude', '--resume', ID]);
    expect(exitResumeHint('e2')).toBeUndefined();
  });

  it('is bounded, dropping the oldest first', () => {
    for (let i = 0; i <= MAX_EXIT_RESUME_HINTS; i++) noteExitScreen(`e${i}`, `claude --resume ${ID}`);
    expect(exitResumeHint('e0')).toBeUndefined();
    expect(exitResumeHint(`e${MAX_EXIT_RESUME_HINTS}`)).toBeDefined();
  });
});
