// A demo's spec: house.json (what every video shares) with the demo's own demo.json over it, and
// every file path absolute. The demo wins; objects merge key by key, a list or a value replaces the
// house's, and null takes a house setting away (JSON Merge Patch, RFC 7396). house.json's `endCard`
// goes the same way under the segment with its id.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';

const house = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', 'house.json');
const isObject = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);

function merge(base, over) {
  if (!isObject(over)) return over;
  const out = isObject(base) ? {...base} : {};
  for (const [key, value] of Object.entries(over)) {
    if (value === null) delete out[key];
    else out[key] = merge(out[key], value);
  }
  return out;
}

// One spec file, its paths resolved against the directory it is in.
function readSpecFile(file) {
  const spec = JSON.parse(fs.readFileSync(file, 'utf8'));
  const abs = (p) => path.resolve(path.dirname(file), p);
  if (spec.setup?.upstream) spec.setup.upstream = abs(spec.setup.upstream);
  if (spec.brand?.image) spec.brand.image = abs(spec.brand.image);
  for (const s of spec.segments || []) if (s.script) s.script = abs(s.script);
  return spec;
}

export function loadSpec(demoDir) {
  const {endCard, ...shared} = readSpecFile(house);
  const spec = merge(shared, readSpecFile(path.resolve(demoDir, 'demo.json')));
  spec.segments = spec.segments.map((s) => (s.id === endCard.id ? merge(endCard, s) : s));
  return spec;
}
