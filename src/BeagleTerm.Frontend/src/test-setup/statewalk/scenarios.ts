/**
 * The scenarios the window driver (scripts/statewalk-driver.mjs) can start, by the fixture a model in
 * tests/Statewalk/models/window names.
 */
import { attachAgentChat } from './agent-chat-attach';
import { startAgentChat } from './agent-chat-start';
import { bringBackTerminalTile } from './terminal-tile-restore';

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

export const scenarios: Record<string, (host: ScenarioHost) => Scenario> = {
  'a-chat-asking-for-its-agent': startAgentChat,
  'a-chat-taking-up-its-agent': attachAgentChat,
  'a-terminal-tile-to-bring-back': bringBackTerminalTile
};
