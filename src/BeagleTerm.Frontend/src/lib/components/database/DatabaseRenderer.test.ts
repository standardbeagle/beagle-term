import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import DatabaseResult from './DatabaseResult.svelte';
import DatabaseSchema from './DatabaseSchema.svelte';

/**
 * The fixtures below are shaped exactly like `DbQueryResult` / `DbSchemaResult` serialize on the
 * wire. They previously used an invented shape (`columns: string[]`, `{ type, value }` cells,
 * `schema.objects`) that the backend has never produced, so these renderers were verified against
 * data they could never receive.
 */
describe('database rendering', () => {
  it('renders typed values losslessly and bounded BLOB metadata', () => {
    const { body } = render(DatabaseResult, {
      props: {
        result: {
          columns: [{ name: 'n' }, { name: 'i' }, { name: 'f' }, { name: 't' }, { name: 'b' }],
          rows: [
            {
              values: [
                { kind: 'Null' },
                { kind: 'Integer', integerValue: '9223372036854775807' },
                { kind: 'Real', realValue: 1.25 },
                { kind: 'Text', textValue: '<safe>' },
                { kind: 'Blob', blobValue: { base64: 'AAE=', byteLength: 1000000, truncated: true } }
              ]
            }
          ],
          truncated: false
        }
      }
    });
    expect(body).toContain('9223372036854775807');
    expect(body).toContain('NULL');
    expect(body).toContain('[BLOB 1000000 bytes, server truncated] AAE=');
    expect(body).toContain('tabindex="0"');
    expect(body).toContain('<table ');
  });

  /** The wire tag casing depends on a serializer detail, so the renderer must not depend on it. */
  it('reads the cell kind case-insensitively', () => {
    const { body } = render(DatabaseResult, {
      props: {
        result: {
          columns: [{ name: 't' }],
          rows: [{ values: [{ kind: 'text', textValue: 'lowercase tag' }] }],
          truncated: false
        }
      }
    });
    expect(body).toContain('lowercase tag');
  });

  it('bounds base64 display while preserving declared BLOB size', () => {
    const base64 = 'A'.repeat(400);
    const { body } = render(DatabaseResult, {
      props: {
        result: {
          columns: [{ name: 'payload' }],
          rows: [{ values: [{ kind: 'Blob', blobValue: { base64, byteLength: 987654, truncated: false } }] }],
          truncated: false
        }
      }
    });
    expect(body).toContain('[BLOB 987654 bytes, display truncated]');
    expect(body).toContain(`${'A'.repeat(256)}…`);
    expect(body).not.toContain('A'.repeat(257));
  });

  it('renders table column schema with accessible semantics', () => {
    const { body } = render(DatabaseSchema, {
      props: {
        schema: {
          tables: [
            {
              name: 'people',
              columns: [
                { name: 'id', declaredType: 'INTEGER', nullable: false, primaryKey: true }
              ]
            },
            {
              name: 'active_people',
              columns: [
                { name: 'name', declaredType: 'TEXT', nullable: true, primaryKey: false }
              ]
            }
          ],
          truncated: false
        }
      }
    });
    expect(body.match(/<table /g)).toHaveLength(2);
    expect(body).toContain('aria-label="people columns"');
    expect(body).toContain('Primary');
    expect(body).toContain('scope="row"');
  });

  it('says when a TEXT cell was truncated by the daemon, and how long it really is', () => {
    const { body } = render(DatabaseResult, {
      props: {
        result: {
          columns: [{ name: 'body' }],
          rows: [{ values: [{ kind: 'Text', textValue: 'prefix', textTruncated: true, textByteLength: 200000 }] }],
          truncated: false
        }
      }
    });
    expect(body).toContain('prefix… [TEXT 200000 bytes, server truncated]');
  });

  /** JSON cannot spell a non-finite double; the daemon sends the named literal as a string. */
  it('renders non-finite REAL values the daemon sends as named literals', () => {
    const { body } = render(DatabaseResult, {
      props: {
        result: {
          columns: [{ name: 'a' }, { name: 'b' }, { name: 'c' }, { name: 'd' }],
          rows: [{
            values: [
              { kind: 'Real', realValue: 'Infinity' },
              { kind: 'Real', realValue: '-Infinity' },
              { kind: 'Real', realValue: 'NaN' },
              { kind: 'Real', realValue: -0.5 }
            ]
          }],
          truncated: false
        }
      }
    });
    const html = body.replace(/<!--[\s\S]*?-->/g, '');   // SSR hydration markers
    const cells = [...html.matchAll(/<td[^>]*>([^<]*)<\/td>/g)].map((m) => m[1]);
    expect(cells).toEqual(['Infinity', '-Infinity', 'NaN', '-0.5']);
  });

  it('says when a table has more columns than the daemon describes', () => {
    const columns = [{ name: 'c0', declaredType: 'TEXT', nullable: true, primaryKey: false }];
    const { body } = render(DatabaseSchema, {
      props: {
        schema: {
          tables: [
            { name: 'wide', columns, columnsTruncated: true },
            { name: 'narrow', columns }
          ],
          truncated: false
        }
      }
    });
    expect(body.match(/Showing the first 256 columns\./g)).toHaveLength(1);
    expect(body).toMatch(/<p role="status"[^>]*>Showing the first 256 columns\.<\/p>/);
  });

  it('makes table names browsable only when asked to', () => {
    const schema = { tables: [{ name: 'people', columns: [] }], truncated: false };
    const plain = render(DatabaseSchema, { props: { schema } }).body;
    const browsable = render(DatabaseSchema, { props: { schema, onSelectTable: () => {} } }).body;

    expect(plain).not.toContain('db-table-button');
    expect(browsable).toContain('db-table-button');
    expect(browsable).toContain('Browse people');
  });

  it('renders empty, loading, error, and unavailable states', () => {
    expect(render(DatabaseResult, { props: { loading: true } }).body).toContain('role="status"');
    const unavailable = render(DatabaseResult, {
      props: { error: 'Database support unavailable' }
    }).body;
    expect(unavailable).toContain('role="alert"');
    expect(unavailable).toContain('Database support unavailable');
  });
});
