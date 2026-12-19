import { describe, expect, it } from 'vitest';
import { historyAcrossMachines, targetHistory } from './console-history';
import type { Execution } from '../types/terminal';

const e = (command: string, hostKey?: string) => ({ id: command + hostKey, command, sessionId: 's', startTime: new Date(), outputs: [], ...(hostKey ? { hostKey } : {}) }) as Execution;

describe('history per target', () => {
  it('recalls only the target machine\'s commands', () => {
    expect(targetHistory([e('ls'), e('cargo test', 'b3'), e('pwd', 'b3'), e('pwd', 'b3')], 'b3')).toEqual(['cargo test', 'pwd']);
  });
  it('searches every machine, newest first, marked with its machine', () => {
    const machines = [{ hostKey: 'local', number: 1, label: 'tablet', home: true }, { hostKey: 'b3', number: 2, label: 'buildhost3', home: false }];
    expect(historyAcrossMachines([e('git status'), e('git log', 'b3'), e('ls')], machines, 'git'))
      .toEqual([{ command: 'git log', hostKey: 'b3', machine: 'buildhost3' }, { command: 'git status', hostKey: 'local', machine: 'tablet' }]);
  });
});
