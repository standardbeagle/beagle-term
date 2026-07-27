import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import DatabaseResult from './DatabaseResult.svelte';
import DatabaseSchema from './DatabaseSchema.svelte';

describe('database rendering', () => {
  it('renders typed values losslessly and bounded BLOB metadata', () => {
    const { body } = render(DatabaseResult, { props: { result: { columns: ['n', 'i', 'f', 't', 'b'], rows: [[
      { type: 'null' }, { type: 'integer', value: '9223372036854775807' },
      { type: 'float', value: 1.25 }, { type: 'text', value: '<safe>' },
      { type: 'blob', base64: 'AAE=', size: 1000000, truncated: true },
    ]] } } });
    expect(body).toContain('9223372036854775807');
    expect(body).toContain('NULL');
    expect(body).toContain('[BLOB 1000000 bytes, server truncated] AAE=');
    expect(body).toContain('tabindex="0"'); expect(body).toContain('<table ');
  });

  it('bounds base64 display while preserving declared BLOB size', () => {
    const base64 = 'A'.repeat(400);
    const { body } = render(DatabaseResult, { props: { result: {
      columns: ['payload'], rows: [[{ type: 'blob', base64, size: 987654, truncated: false }]],
    } } });
    expect(body).toContain('[BLOB 987654 bytes, display truncated]');
    expect(body).toContain(`${'A'.repeat(256)}…`);
    expect(body).not.toContain('A'.repeat(257));
  });

  it('renders table and view column schema with accessible semantics', () => {
    const { body } = render(DatabaseSchema, { props: { schema: { objects: [
      { name: 'people', kind: 'table', columns: [{ name: 'id', dataType: 'INTEGER', nullable: false, primaryKey: true }] },
      { name: 'active_people', kind: 'view', columns: [{ name: 'name', dataType: 'TEXT', nullable: true }] },
    ] } } });
    expect(body.match(/<table /g)).toHaveLength(2);
    expect(body).toContain('aria-label="people columns"');
    expect(body).toContain('Primary'); expect(body).toContain('scope="row"');
  });

  it('renders empty, loading, error, and unavailable states', () => {
    expect(render(DatabaseResult, { props: { loading: true } }).body).toContain('role="status"');
    const unavailable = render(DatabaseResult, { props: { error: 'CapabilityUnavailable' } }).body;
    expect(unavailable).toContain('role="alert"'); expect(unavailable).toContain('CapabilityUnavailable');
  });
});
