import { describe, expect, it } from 'vitest';
import { refusalOf, refusalReply, safeToDeliverLate } from './late-delivery';

describe('what may reach the backend late', () => {
  // The acts that must never be replayed: adding one of them to the safe list is the bug this guards.
  it.each([
    'process:input', 'process:kill', 'process:spawn', 'screen:input',
    'sm:exec', 'sm:cancel', 'sm:disconnect', 'sm:prompt-answer', 'desktop:shutdown',
    'acp:input', 'acp:create', 'acp:abort', 'acp:permissionResponse', 'chat:answer',
    'auth:response', 'secret:consent', 'file:write', 'db:query', 'update:apply', 'update:notice:answer',
    'delivery:takeBack', 'connection:detach', 'connection:replaceServer', 'connection:stopLocalHolder'
  ])('refuses %s', (type) => {
    expect(safeToDeliverLate(type)).toBe(false);
  });

  it('holds the removal of a preference as it holds its value, so that the last of them wins', () => {
    for (const type of ['ui:pref:set', 'ui:pref:delete']) expect(safeToDeliverLate(type)).toBe(true);
  });

  it('refuses a type it does not know', () => {
    expect(safeToDeliverLate('something:new')).toBe(false);
  });
});

describe('a refusal', () => {
  it('is told to the user unless a caller, the block or the page itself deals with it', () => {
    expect(refusalOf('process:input', 'refused', { correlationId: 'c' }).tellUser).toBe(true);
    expect(refusalOf('something:new', 'refused', {}).tellUser).toBe(true);
    // rpc.ts sends its id under both spellings and settles its caller.
    expect(refusalOf('desktop:shutdown', 'refused', { correlationId: 'c', requestId: 'c' }).tellUser).toBe(false);
    expect(refusalOf('sm:exec', 'refused', { executionId: 'e' }).tellUser).toBe(false);
    expect(refusalOf('rpc:cancel', 'refused', { correlationId: 'c' }).tellUser).toBe(false);
  });

  it('answers as the backend would have, with the ids its sender matches on', () => {
    expect(refusalReply('sm:exec', { executionId: 'e', sessionManagerId: 's' }))
      .toMatchObject({ type: 'sm:exec:error', payload: { executionId: 'e', sessionManagerId: 's', code: 'link-down' } });
    expect(refusalReply('acp:permissionResponse', { sessionId: 'a', requestId: 'r' }))
      .toMatchObject({ type: 'acp:error', payload: { sessionId: 'a', requestId: 'r', code: 'link-down' } });
    expect(refusalReply('update:apply', {})).toBeNull();
  });
});
