/**
 * The first connect to an SSH host that has no session server: the words of the question. The backend stops such a
 * connect before anything is written on the host (HostSetupKind.FirstInstall). Its two answers: first-install.ts.
 */
import type { HostSetup } from '$lib/stores/connection.svelte';

export const FIRST_INSTALL = 'firstinstall';

export const isFirstInstall = (setup: Pick<HostSetup, 'kind'> | null | undefined): boolean => setup?.kind === FIRST_INSTALL;

export const TEXT = {
  heading: (host: string) => `Choose how to connect to ${host}`,
  body: (host: string, size: string | null) =>
    `Nothing has been sent to ${host} yet. BeagleTerm's helper is a ${size ? `${size} ` : ''}session server that installs in ~/.beagle-term ` +
    'under your account. It keeps running after you disconnect so your shells and programs keep running too. ' +
    'It needs no root or internet access on the server.',
  send: 'Install helper and connect',
  sendGives: 'Shells and programs keep running after disconnects, ready when you reconnect.',
  plain: 'Use plain SSH',
  plainGives: 'Sends nothing. Your login shell ends when the connection closes.',
  phrase: 'helper not installed',
  connected: (host: string) => `Connected. The helper is installed on ${host}.`,
  switchToPlain: 'Switch to plain SSH',
  notDone: 'Could not start the connection',
  sendNotDone: (host: string) =>
    `BeagleTerm's background process did not accept your choice. Nothing was sent to ${host}. Press the button again.`,
  plainNotDone:
    'BeagleTerm could not open a plain SSH terminal. It asked for any active transfer to stop. Try again or run `ssh` in a terminal.'
} as const;

/** "71 MB", or null when the app cannot say before it has packed the files. */
export const sizeText = (setup: Pick<HostSetup, 'sizeMb'>): string | null =>
  typeof setup.sizeMb === 'number' && setup.sizeMb > 0 ? `${setup.sizeMb} MB` : null;
