/**
 * The collector's reading of docs/privacy/telemetry-schema.v1.json — the same file the app validates
 * against before it sends (BeagleTerm.Telemetry.TelemetrySchema). Anything the file does not name is
 * refused: an unknown field, a key or value outside its list, a string that does not match its pattern.
 *
 * The node types and their meaning must stay exactly the C# validator's; test/schema.test.ts runs both
 * against the shared verdicts in docs/privacy/telemetry-schema-cases.json.
 */
import schemaJson from '../../../docs/privacy/telemetry-schema.v1.json';

type Node =
  | { ref: string }
  | { type: 'const'; value: unknown }
  | { type: 'string'; pattern?: string; maxLength?: number }
  | { type: 'enum'; values: string[] }
  | { type: 'object'; required?: string[]; fields: Record<string, Node> }
  | { type: 'map'; keys: Node; values: Node }
  | { type: 'list'; maxItems: number; items: Node };

interface SchemaFile {
  version: number;
  limits: { maxBatchBytes: number; maxFeedbackBytes: number };
  definitions: Record<string, Node>;
  batch: Node;
  feedback: Node;
}

const MAX_PROBLEMS = 20;

export class TelemetrySchema {
  readonly version: number;
  readonly maxBatchBytes: number;
  readonly maxFeedbackBytes: number;
  private readonly patterns = new Map<string, RegExp>();

  constructor(private readonly file: SchemaFile) {
    this.version = file.version;
    this.maxBatchBytes = file.limits.maxBatchBytes;
    this.maxFeedbackBytes = file.limits.maxFeedbackBytes;
  }

  /** The values an enum definition allows (e.g. `feature`, `count`). */
  enumValues(definition: string): string[] {
    const node = this.resolve(this.file.definitions[definition]);
    return 'type' in node && node.type === 'enum' ? [...node.values] : [];
  }

  /** Problems with a usage-statistics batch; empty when it is allowed. `bytes` is the request body's size. */
  validateBatch(value: unknown, bytes: number): string[] {
    return this.validate(value, this.file.batch, bytes, this.maxBatchBytes);
  }

  /** Problems with a feedback message; empty when it is allowed. */
  validateFeedback(value: unknown, bytes: number): string[] {
    return this.validate(value, this.file.feedback, bytes, this.maxFeedbackBytes);
  }

  private validate(value: unknown, node: Node, bytes: number, max: number): string[] {
    const problems: string[] = [];
    if (bytes > max) problems.push(`$: ${bytes} bytes is over the ${max}-byte limit`);
    this.check(value, node, '$', problems);
    return problems;
  }

  private resolve(node: Node | undefined): Exclude<Node, { ref: string }> {
    let n = node;
    // A ref chain is a few links in a file we ship; the bound only stops a typo looping.
    for (let hops = 0; hops < 8 && n && 'ref' in n; hops++) n = this.file.definitions[n.ref];
    if (!n || 'ref' in n) throw new Error('telemetry schema: unresolvable ref');
    return n;
  }

  private pattern(source: string): RegExp {
    let rx = this.patterns.get(source);
    if (!rx) {
      rx = new RegExp(source, 'u');
      this.patterns.set(source, rx);
    }
    return rx;
  }

  private check(value: unknown, raw: Node, at: string, problems: string[]): void {
    if (problems.length > MAX_PROBLEMS) return;
    const node = this.resolve(raw);
    switch (node.type) {
      case 'const':
        if (JSON.stringify(value) !== JSON.stringify(node.value)) problems.push(`${at}: must be ${JSON.stringify(node.value)}`);
        return;
      case 'string': {
        if (typeof value !== 'string') { problems.push(`${at}: must be a string`); return; }
        if (node.maxLength !== undefined && value.length > node.maxLength) { problems.push(`${at}: longer than ${node.maxLength}`); return; }
        if (node.pattern !== undefined) {
          // The whole string must match (the C# side checks the same; .NET's `$` would allow a final newline).
          const m = this.pattern(node.pattern).exec(value);
          if (!m || m.index !== 0 || m[0].length !== value.length) problems.push(`${at}: does not match its pattern`);
        }
        return;
      }
      case 'enum':
        if (typeof value !== 'string' || !node.values.includes(value)) problems.push(`${at}: not an allowed value`);
        return;
      case 'object': {
        if (!isPlainObject(value)) { problems.push(`${at}: must be an object`); return; }
        for (const [name, child] of Object.entries(value)) {
          const field = Object.hasOwn(node.fields, name) ? node.fields[name] : undefined;
          if (!field) { problems.push(`${at}: field '${shorten(name)}' is not allowed`); continue; }
          this.check(child, field, `${at}.${name}`, problems);
        }
        for (const r of node.required ?? []) if (!Object.hasOwn(value, r)) problems.push(`${at}: '${r}' is required`);
        return;
      }
      case 'map': {
        if (!isPlainObject(value)) { problems.push(`${at}: must be an object`); return; }
        for (const [key, child] of Object.entries(value)) {
          const before = problems.length;
          this.check(key, node.keys, `${at}.<key>`, problems);
          if (problems.length > before) continue;
          this.check(child, node.values, `${at}.${key}`, problems);
        }
        return;
      }
      case 'list': {
        if (!Array.isArray(value)) { problems.push(`${at}: must be a list`); return; }
        if (value.length > node.maxItems) problems.push(`${at}: more than ${node.maxItems} items`);
        value.forEach((item, i) => this.check(item, node.items, `${at}[${i}]`, problems));
        return;
      }
      default:
        problems.push(`${at}: schema type '${(node as { type: string }).type}' is unknown`);
    }
  }
}

function isPlainObject(v: unknown): v is Record<string, unknown> {
  return typeof v === 'object' && v !== null && !Array.isArray(v);
}

// A rejected field name is the caller's own input; the answer quotes only a little of it.
function shorten(s: string): string {
  return s.length <= 24 ? s : `${s.slice(0, 24)}…`;
}

export const schema = new TelemetrySchema(schemaJson as unknown as SchemaFile);
