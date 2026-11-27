import { describe, it, expect } from 'vitest';
import {
  decodePreference, encodePreference, groupPreferences, listedPreferences, matchesPreferenceQuery, parsePreferenceInput,
  validatePreference, type EnumPreferenceSchema, type NumberPreferenceSchema, type PreferenceSchema
} from './schema';

const view: EnumPreferenceSchema = {
  id: 'fileListing.defaultView', section: 'File listing (ls)', title: 'Default view',
  description: 'The view a new listing opens in.', type: 'enum', default: 'last',
  values: [{ value: 'last', label: 'Last used' }, { value: 'grid', description: 'Names in a grid' }]
};
const count: NumberPreferenceSchema = {
  id: 'x.count', section: 'X', title: 'Count', description: 'How many.', type: 'number',
  default: 5, min: 1, max: 10, integer: true
};
const flag: PreferenceSchema = { id: 'x.flag', section: 'X', title: 'Flag', description: 'On or off.', type: 'boolean', default: false };
const text: PreferenceSchema = { id: 'x.text', section: 'X', title: 'Text', description: 'Words.', type: 'string', default: '', maxLength: 5 };

describe('validatePreference', () => {
  it('accepts only declared enum values', () => {
    expect(validatePreference(view, 'grid')).toBe('grid');
    expect(validatePreference(view, 'tiles')).toBeUndefined();
    expect(validatePreference(view, 3)).toBeUndefined();
  });

  it('clamps and rounds numbers, refuses non-finite ones', () => {
    expect(validatePreference(count, 99)).toBe(10);
    expect(validatePreference(count, 0)).toBe(1);
    expect(validatePreference(count, 3.6)).toBe(4);
    expect(validatePreference(count, Number.NaN)).toBeUndefined();
    expect(validatePreference(count, '3')).toBeUndefined();
  });

  it('checks booleans and string length by type', () => {
    expect(validatePreference(flag, true)).toBe(true);
    expect(validatePreference(flag, 'true')).toBeUndefined();
    expect(validatePreference(text, 'abcde')).toBe('abcde');
    expect(validatePreference(text, 'abcdef')).toBeUndefined();
  });
});

describe('stored form', () => {
  it('round-trips every type through JSON', () => {
    for (const [schema, value] of [[view, 'grid'], [count, 7], [flag, true], [text, '']] as const) {
      expect(decodePreference(schema, encodePreference(value))).toBe(value);
    }
  });

  it('reads unset, garbage, wrong-typed and out-of-range values as "use the default"', () => {
    expect(decodePreference(view, null)).toBeUndefined();
    expect(decodePreference(view, '')).toBeUndefined();
    expect(decodePreference(view, '{nope')).toBeUndefined();
    expect(decodePreference(view, '"tiles"')).toBeUndefined();
    expect(decodePreference(flag, '"true"')).toBeUndefined();
    // Clamping would turn it into a different number than the one written.
    expect(decodePreference(count, '99')).toBeUndefined();
  });
});

describe('parsePreferenceInput', () => {
  it('parses typed numbers and refuses empty or non-numeric text', () => {
    expect(parsePreferenceInput(count, '8')).toBe(8);
    expect(parsePreferenceInput(count, '')).toBeUndefined();
    expect(parsePreferenceInput(count, 'abc')).toBeUndefined();
  });
});

describe('matchesPreferenceQuery', () => {
  it('needs every term somewhere in id, title, description, section or enum values', () => {
    expect(matchesPreferenceQuery(view, '', false)).toBe(true);
    expect(matchesPreferenceQuery(view, 'fileListing', false)).toBe(true);
    expect(matchesPreferenceQuery(view, 'DEFAULT view', false)).toBe(true);
    expect(matchesPreferenceQuery(view, '(ls)', false)).toBe(true);
    expect(matchesPreferenceQuery(view, 'names grid', false)).toBe(true);
    expect(matchesPreferenceQuery(view, 'grid clipboard', false)).toBe(false);
  });

  it('@modified keeps only changed settings', () => {
    expect(matchesPreferenceQuery(view, '@modified', false)).toBe(false);
    expect(matchesPreferenceQuery(view, '@modified view', true)).toBe(true);
  });
});

describe('groupPreferences', () => {
  it('groups by section alphabetically, then sorts by order and title', () => {
    const late: PreferenceSchema = { ...flag, id: 'x.a', title: 'Aardvark', order: 2 };
    const groups = groupPreferences([count, view, late, flag, text]);
    expect(groups.map((g) => g.section)).toEqual(['File listing (ls)', 'X']);
    expect(groups[1].items.map((s) => s.title)).toEqual(['Count', 'Flag', 'Text', 'Aardvark']);
  });
});

describe('listedPreferences', () => {
  it('leaves out a setting another Settings page draws itself, so it is never shown twice', () => {
    const base = { title: 't', description: 'd', section: 'S', type: 'boolean' as const, default: false };
    const listed = listedPreferences([
      { ...base, id: 'a.one' },
      { ...base, id: 'b.two', shownOn: 'general' }
    ]);
    expect(listed.map((s) => s.id)).toEqual(['a.one']);
  });
});
