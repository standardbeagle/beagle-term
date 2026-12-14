import { describe, expect, it } from 'vitest';
import { mcpWithheldNotice } from './acp-mcp-notice';

describe('mcpWithheldNotice', () => {
  it('is null when nothing was withheld', () => {
    expect(mcpWithheldNotice({ mcp: { offered: ['beagleterm'], withheld: [] } })).toBeNull();
    expect(mcpWithheldNotice({})).toBeNull();
    expect(mcpWithheldNotice(null)).toBeNull();
  });

  it('names each withheld server and why, in words', () => {
    expect(mcpWithheldNotice({
      mcp: { withheld: [{ name: 'docs', reason: 'transport-unsupported' }, { name: 'gh', reason: 'secret-not-held: GITHUB_TOKEN' }] },
    })).toBe('Not given to this agent: docs (this agent cannot reach an http/sse server); gh (the secret GITHUB_TOKEN is not available on this host).');
  });
});
