import { describe, expect, it } from 'vitest';
import cases from '../../../docs/privacy/telemetry-schema-cases.json';
import { schema } from '../src/schema';
import { rangeMin } from '../src/store';

type Case = { name: string; valid: boolean; payload: unknown };
const size = (v: unknown) => new TextEncoder().encode(JSON.stringify(v)).byteLength;

// The same file of verdicts the app's TelemetrySchemaTests.TheSharedCasesAgreeWithTheClient reads:
// one schema, two validators, one answer for every case.
describe('shared schema cases', () => {
  for (const c of cases.batch as Case[]) {
    it(`batch: ${c.name} is ${c.valid ? 'allowed' : 'refused'}`, () => {
      expect(schema.validateBatch(c.payload, size(c.payload)).length === 0).toBe(c.valid);
    });
  }
  for (const c of cases.feedback as Case[]) {
    it(`feedback: ${c.name} is ${c.valid ? 'allowed' : 'refused'}`, () => {
      expect(schema.validateFeedback(c.payload, size(c.payload)).length === 0).toBe(c.valid);
    });
  }
});

describe('schema vocabulary', () => {
  it('every count range has a lower bound the aggregates can add', () => {
    const ranges = schema.enumValues('count');
    expect(ranges.length).toBeGreaterThan(0);
    for (const r of ranges) expect(rangeMin(r)).toBeGreaterThan(0);
  });

  it('a body over the limit is refused however valid it is', () => {
    const ok = (cases.batch as Case[])[0].payload;
    expect(schema.validateBatch(ok, schema.maxBatchBytes + 1)).toContainEqual(expect.stringMatching(/limit/));
  });

  it('a prototype key is a field like any other: not on the list, refused', () => {
    const payload = JSON.parse(
      '{"schema":1,"installId":"3f9c1b0e8a7d4c2b9e6f5a4d3c2b1a09","day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64"},"__proto__":{"x":1},"features":{"constructor":"1"}}',
    );
    const problems = schema.validateBatch(payload, size(payload));
    expect(problems.length).toBeGreaterThanOrEqual(2);
  });
});
