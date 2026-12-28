import { describe, expect, it } from 'vitest';
import { MAX_POST_DRAFTS, createPostDrafts, draftKeyOf } from './post-drafts';

describe('half-written answers', () => {
  it('keeps the most recently written few', () => {
    const d = createPostDrafts<string>();
    for (let i = 0; i < MAX_POST_DRAFTS; i++) d.keep(`k${i}`, `v${i}`);
    d.keep('k0', 'again');
    d.keep('new', 'x');
    expect(d.get('k0')).toBe('again');
    expect(d.get('k1')).toBeUndefined();
    expect(d.get('k2')).toBe('v2');
    d.forget('k2');
    expect(d.get('k2')).toBeUndefined();
  });

  it('a question posted again under the same id is another one', () => {
    const p = { hostKey: 'local', id: 'n1', postedAt: '2026-12-01T09:00:00Z' };
    expect(draftKeyOf(p)).not.toBe(draftKeyOf({ ...p, postedAt: '2026-12-01T09:01:00Z' }));
    expect(draftKeyOf(p)).not.toBe(draftKeyOf({ ...p, hostKey: 'wsl' }));
  });
});
