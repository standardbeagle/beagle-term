/**
 * Fails the test during which something tried to start a real agent CLI.
 *
 * The backend refuses the start and appends a line to `.agent-refusals/<instance>.log` (AgentStandIns in
 * the daemon, agent-guard/_refuse for a name typed in a shell). The refusal alone is easy to miss: the spec
 * that prompted this guard was green while it drove the machine owner's signed-in CLI. So each new line is
 * charged to the test that just ended in that lane, and what no test can be charged with fails the run.
 *
 * A reporter, not a fixture: the specs import `test` from three places and one fixture reaches none of them
 * all. List it FIRST: it marks the result before the list and JSON reporters read it.
 *
 * A test that provokes a refusal on purpose says so before it does:
 *   test.info().annotations.push({ type: EXPECTED_REFUSAL, description: 'codex' });
 */
import type { FullResult, Reporter, TestCase, TestResult } from '@playwright/test/reporter';
import fs from 'node:fs';
import path from 'node:path';

export const EXPECTED_REFUSAL = 'expected-agent-refusal';

export const AGENT_REFUSALS_DIR = path.resolve(__dirname, '..', '.agent-refusals');

export function agentRefusalsLog(instance: string): string {
  return path.join(AGENT_REFUSALS_DIR, `${instance}.log`);
}

type Refusal = { agent: string; message: string };

export default class AgentRefusalsReporter implements Reporter {
  private readonly read = new Map<string, number>();
  private failed = false;

  onBegin(): void {
    // What an earlier run left is not this run's.
    for (const log of this.logs()) this.read.set(log, fs.statSync(log).size);
  }

  onTestEnd(test: TestCase, result: TestResult): void {
    const base = process.env.BEAGLE_E2E_INSTANCE || 'e2e';
    const instance = result.parallelIndex > 0 ? `${base}-w${result.parallelIndex}` : base;
    const expected = test.annotations.filter((a) => a.type === EXPECTED_REFUSAL).map((a) => a.description);
    const refusals = this.unread(agentRefusalsLog(instance)).filter((r) => !expected.includes(r.agent));
    if (refusals.length === 0) return;
    this.failed = true;
    for (const { message } of refusals) result.errors.push({ message });
    result.error ??= result.errors[0];
    if (result.status === 'passed' || result.status === 'skipped') result.status = 'failed';
  }

  async onEnd(): Promise<{ status?: FullResult['status'] } | undefined> {
    for (const log of this.logs()) {
      for (const { message } of this.unread(log)) {
        this.failed = true;
        console.error(`\n[agent guard] after the last test, in ${path.basename(log)}: ${message}`);
      }
    }
    return this.failed ? { status: 'failed' } : undefined;
  }

  printsToStdio(): boolean {
    return false;
  }

  private logs(): string[] {
    if (!fs.existsSync(AGENT_REFUSALS_DIR)) return [];
    return fs.readdirSync(AGENT_REFUSALS_DIR).filter((f) => f.endsWith('.log')).map((f) => path.join(AGENT_REFUSALS_DIR, f));
  }

  private unread(log: string): Refusal[] {
    if (!fs.existsSync(log)) return [];
    const bytes = fs.readFileSync(log);
    const from = this.read.get(log) ?? 0;
    this.read.set(log, bytes.length);
    return bytes.subarray(from).toString('utf8').split(/\r?\n/).filter(Boolean).map((line) => {
      const [, agent = '', message = line] = line.split('\t');
      return { agent, message };
    });
  }
}
