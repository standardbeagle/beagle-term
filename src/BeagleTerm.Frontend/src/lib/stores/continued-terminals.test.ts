import { beforeEach, describe, expect, it } from 'vitest';
import { forgetPayload, rememberContinued, resetContinued } from './continued-terminals';

describe('what the server is told when a lost terminal leaves a desktop', () => {
  beforeEach(resetContinued);

  it('is only its id when the user dismissed it', () => {
    rememberContinued('p-reopened');
    expect(forgetPayload('p-dismissed')).toEqual({ id: 'p-dismissed' });
  });

  it('says so when it was reopened', () => {
    rememberContinued('p-reopened');
    expect(forgetPayload('p-reopened')).toEqual({ id: 'p-reopened', reason: 'continued' });
  });
});
