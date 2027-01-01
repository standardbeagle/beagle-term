import { describe, it, expect } from 'vitest';
import {
  questionEntry,
  elicitationFields, initialValues, firstProblem, elicitationContent, readElicitation, type ElicitationField
} from './acp-elicitation';

// Trimmed from what codex-acp sent for a plan-mode question on 2026-12-12.
const codexSchema = {
  type: 'object',
  properties: {
    color: {
      title: 'Which color do you prefer?', description: 'Color', type: 'string',
      _meta: { codex: { isOther: true, isSecret: false } },
      oneOf: [
        { const: 'Red', title: 'Red', description: 'Choose red.' },
        { const: 'Blue', title: 'Blue', description: 'Choose blue.' },
        { const: 'None of the above', title: 'None of the above' }
      ]
    },
    color_note: { type: 'string', title: 'Additional answer or note' }
  },
  required: ['color']
};

describe('acp-elicitation', () => {
  it("reads codex's question as a required choice plus an optional note", () => {
    const fields = elicitationFields(codexSchema);
    expect(fields.map((f) => [f.key, f.kind, f.required])).toEqual([
      ['color', 'choice', true],
      ['color_note', 'text', false]
    ]);
    const choice = fields[0];
    expect(choice.kind === 'choice' && choice.choices.map((c) => c.value)).toEqual(['Red', 'Blue', 'None of the above']);
  });

  it('blocks Submit until a required question is answered, and leaves an unwritten note out', () => {
    const fields = elicitationFields(codexSchema);
    const values = initialValues(fields);
    expect(firstProblem(fields, values)?.key).toBe('color');
    values.color = 'Blue';
    expect(firstProblem(fields, values)).toBeNull();
    expect(elicitationContent(fields, values)).toEqual({ color: 'Blue' });
  });

  it('types numbers, booleans and multi-choice as the schema says', () => {
    const fields = elicitationFields({
      type: 'object',
      properties: {
        count: { type: 'integer', minimum: 1, maximum: 5 },
        ok: { type: 'boolean', default: true },
        tags: { type: 'array', items: { enum: ['a', 'b'], enumNames: ['A', 'B'] } },
        secret: { type: 'string', _meta: { codex: { isSecret: true } } }
      },
      required: ['count']
    });
    expect(fields.map((f) => f.kind)).toEqual(['number', 'boolean', 'multi', 'text']);
    expect(fields[3].secret).toBe(true);

    const values = initialValues(fields);
    values.count = 7;
    expect(firstProblem(fields, values)?.message).toMatch(/at most 5/);
    values.count = 2.5;
    expect(firstProblem(fields, values)?.message).toMatch(/whole number/);
    values.count = 3;
    values.tags = ['b'];
    expect(elicitationContent(fields, values)).toEqual({ count: 3, ok: true, tags: ['b'] });
  });

  it('reads an unrecognised property as free text, so a question is always answerable', () => {
    const fields = elicitationFields({ type: 'object', properties: { x: { type: 'mystery' } } });
    expect(fields[0].kind).toBe('text');
    expect(elicitationFields(null)).toEqual([]);
  });

  it('takes own words in place of a choice where the field allows them', () => {
    const field: ElicitationField = {
      kind: 'choice', key: 'color', title: 'Color', required: true, ownWordsKey: 'color_own', choices: [{ value: 'red', label: 'red' }]
    };
    expect(firstProblem([field], { color_own: '  ' })?.key).toBe('color');
    expect(firstProblem([field], { color_own: 'teal' })).toBeNull();
    expect(elicitationContent([field], { color_own: ' teal ' })).toEqual({ color_own: 'teal' });
    expect(elicitationContent([field], { color: 'red', color_own: '' })).toEqual({ color: 'red' });
  });

  it('tells a question from a permission prompt', () => {
    expect(readElicitation({ kind: 'permission' })).toBeNull();
    expect(readElicitation({ kind: 'elicitation', elicitation: { mode: 'sideways' } })).toBeNull();
    expect(readElicitation({
      kind: 'elicitation', elicitation: { mode: 'url', message: 'Sign in', url: 'https://x.test/a', site: 'x.test' }
    })).toEqual({ mode: 'url', message: 'Sign in', requestedSchema: undefined, url: 'https://x.test/a', site: 'x.test' });
  });
});

describe('questionEntry', () => {
  it('has one entry for a question and its box for other words, and keeps a secret choice to itself', () => {
    const choices = { oneOf: [{ const: 'a', title: 'Alpha' }, { const: 'b', title: 'Beta' }] };
    const asked = { mode: 'form' as const, message: 'Two', requestedSchema: { type: 'object', properties: {
      q1: { type: 'string', title: 'First?', ...choices }, q1_other: { type: 'string', title: 'Other' },
      q2: { type: 'string', title: 'Second?', ...choices, _meta: { codex: { isSecret: true } } }, q2_other: { type: 'string', title: 'Other' }
    } } };
    expect(elicitationFields(asked.requestedSchema).map((f) => f.secret ?? false)).toEqual([false, false, true, true]);
    const entry = questionEntry('r', asked, { action: 'accept', content: { q1_other: 'mine', q2: 'b', q2_other: 'given, not kept' } });
    expect(entry.input).toEqual({ questions: [{ question: 'First?' }, { question: 'Second?' }] });
    expect(entry.answers).toEqual([{ question: 'First?', answer: 'mine' }, { question: 'Second?', answer: 'Given, not shown' }]);
  });
});
