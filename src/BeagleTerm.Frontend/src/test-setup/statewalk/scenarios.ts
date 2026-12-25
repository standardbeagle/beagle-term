/**
 * The scenarios the window driver (scripts/statewalk-driver.mjs) can start, by the fixture a model in
 * tests/Statewalk/models/window names. They are found, not listed: every other file in this folder is one, and exports its
 * `fixture` and `start`. StatewalkModelsTests (fast gate) holds models to scenarios.
 */

export interface BackendMessage { type: string; payload: Record<string, unknown> }

export interface ScenarioHost {
  /** `sent` is called with each message the window sends; `deliver` hands the window one from the backend. */
  link: { sent: (message: BackendMessage) => void; deliver: (message: BackendMessage) => void };
  passTime(ms: number): void;
}

export interface Scenario {
  /** Performs one of the model's actions; false when there is none of that name. */
  perform(action: string, instance: string): boolean;
  /** The state an instance of the model is in, read from the window or from what it sent. */
  observe(instance: string): string;
}

type Start = (host: ScenarioHost) => Scenario;

const files = import.meta.glob<{ fixture?: string; start?: Start }>(['./*.ts', '!./scenarios.ts'], { eager: true });

export const scenarios: Record<string, Start> = {};
for (const [file, { fixture, start }] of Object.entries(files)) {
  if (!fixture || !start) throw new Error(`${file} drives no model: it needs \`export const fixture\`, the fixture its model names, and \`start\``);
  if (scenarios[fixture]) throw new Error(`${file} names the fixture '${fixture}', and another file does too`);
  scenarios[fixture] = start;
}
