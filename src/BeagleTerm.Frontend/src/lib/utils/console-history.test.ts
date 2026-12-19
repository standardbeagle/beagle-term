import { describe, expect, it } from 'vitest';
import { targetHistory } from './console-history';
import type { Execution } from '../types/terminal';

const e = (command: string, hostKey?: string) => ({ id: command + hostKey, command, sessionId: 's', startTime: new Date(), outputs: [], ...(hostKey ? { hostKey } : {}) }) as Execution;

describe('history per target', () => {
  it('recalls only the target machine\'s commands', () => {
    expect(targetHistory([e('ls'), e('cargo test', 'b3'), e('pwd', 'b3'), e('pwd', 'b3')], 'b3')).toEqual(['cargo test', 'pwd']);
  });
});
