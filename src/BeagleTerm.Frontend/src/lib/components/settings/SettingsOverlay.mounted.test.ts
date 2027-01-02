// @vitest-environment happy-dom
/**
 * The Settings screen's shared behaviour (docs/design/settings/UX.md), driven through the real
 * overlay and the Secrets page — the page with the most to lose: a typed value.
 */
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  vault: [] as Record<string, unknown>[],
  calls: [] as { method: string; payload: Record<string, unknown> | undefined }[],
  failNext: null as string | null,
  profiles: [] as { value: string; browser: string; name: string }[],
  handlers: new Map<string, (p: unknown) => void>(),
}));

vi.mock('$lib/stores/messages', () => ({
  on: (type: string, fn: (p: unknown) => void) => { h.handlers.set(type, fn); return () => {}; },
  send: () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {},
}));

vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (method: string, payload?: Record<string, unknown>) => {
    h.calls.push({ method, payload });
    if (h.failNext && method !== 'secret:list' && method !== 'secret:usage') {
      const message = h.failNext;
      h.failNext = null;
      return { ok: false, error: { message } };
    }
    switch (method) {
      case 'secret:list':
        return { ok: true, value: { protection: 'dpapi', osProtected: true, secrets: h.vault.map((s) => ({ ...s })) } };
      case 'browser:profiles':
        return { ok: true, value: { profiles: h.profiles } };
      case 'ui:pref:list':
        return { ok: true, value: { prefs: [] } };
      case 'secret:usage':
        return { ok: true, value: { usage: [] } };
      case 'secret:put':
      case 'secret:update': {
        const { value: _value, ...meta } = payload ?? {};
        const at = h.vault.findIndex((s) => s.name === meta.name);
        const prev = at >= 0 ? h.vault[at] : { lastUsed: {}, redacted: true };
        const next = { ...prev, ...meta };
        if (at >= 0) h.vault[at] = next;
        else h.vault.push(next);
        return { ok: true, value: next };
      }
      case 'secret:resolveHost':
        // The backend's answer (SecretHostKey): the page sends what was typed and stores the key.
        return payload?.host === 'wsl:Ubuntu-24.04'
          ? { ok: true, value: { connectionKey: 'Ubuntu-24.04' } }
          : { ok: false, error: { message: 'Write user@host[:port] for SSH, an SSH host alias, or a WSL distro name.' } };
      case 'secret:delete':
        h.vault = h.vault.filter((s) => s.name !== payload?.name);
        return { ok: true, value: {} };
      default:
        return { ok: true, value: {} };
    }
  },
}));

vi.mock('$lib/stores/connection.svelte', () => ({
  connectionStore: { connectionStates: new Map([['beagle@buildhost3:22', {}]]) },
  LOCAL_CONNECTION_KEY: 'local',
}));

import { mount, unmount, tick } from 'svelte';
import SettingsOverlay from '../SettingsOverlay.svelte';
import { settingsDialog } from '$lib/stores/settings-dialog.svelte';
import { browserProfile, browserProfiles } from '$lib/stores/browser-profile.svelte';
import { settingsStore } from '$lib/stores/settings.svelte';
import { secretsStore } from '$lib/stores/secrets.svelte';
import { secretConsentStore } from '$lib/stores/secret-consent.svelte';
import { telemetryStore, type TelemetryStatus } from '$lib/stores/telemetry.svelte';

let host: HTMLElement;
let mounted: Record<string, unknown> | null = null;
let onClose: ReturnType<typeof vi.fn>;

async function settle() {
  for (let i = 0; i < 6; i++) {
    await tick();
    await Promise.resolve();
  }
}

const q = <E extends Element = HTMLElement>(sel: string) => host.querySelector<E & HTMLElement>(sel);
const qa = (sel: string) => [...host.querySelectorAll<HTMLElement>(sel)];
const byText = (sel: string, text: string | RegExp) =>
  qa(sel).find((el) => (typeof text === 'string' ? el.textContent?.trim() === text : text.test(el.textContent ?? '')));
function button(text: string | RegExp): HTMLButtonElement {
  const b = byText('button', text) as HTMLButtonElement | undefined;
  if (!b) throw new Error(`no button ${text}`);
  return b;
}
function type(el: HTMLInputElement, value: string) {
  el.value = value;
  el.dispatchEvent(new Event('input', { bubbles: true }));
}
function key(el: Element, k: string) {
  el.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));
}
function field(label: string): HTMLInputElement {
  const l = byText('label', new RegExp(`^${label}`)) as HTMLLabelElement | undefined;
  const el = l && (host.querySelector<HTMLInputElement>(`#${CSS.escape(l.htmlFor)}`));
  if (!el) throw new Error(`no field ${label}`);
  return el;
}

async function openSecrets() {
  settingsDialog.open({ category: 'secrets' });
  await settle();
  // The page may have loaded before a test seeded the vault (the screen reopens at its last page).
  await secretsStore.refresh();
  await settle();
}

beforeEach(async () => {
  h.vault = [];
  h.calls = [];
  h.failNext = null;
  secretsStore.secrets = [];
  telemetryStore._setStatus(null);
  onClose = vi.fn();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(SettingsOverlay, { target: host, props: { onClose } } as never) as Record<string, unknown>;
  await settle();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host.remove();
});

describe('Settings → Secrets on the collection editor', () => {
  it('opens the add form at the top with focus in the first field, and explains an empty list', async () => {
    await openSecrets();
    expect(host.textContent).toContain('No secrets yet');
    button('+ Add secret').click();
    await settle();
    const form = q('[data-sk-editor]')!;
    expect(form.getAttribute('aria-label')).toBe('New secret');
    expect(document.activeElement).toBe(field('Name'));
  });

  it('does not open in red, and on Save says what is missing and focuses it', async () => {
    await openSecrets();
    button('+ Add secret').click();
    await settle();
    expect(qa('[data-sk-editor] .sk-error')).toHaveLength(0);
    button('Add secret').click();
    await settle();
    expect(host.textContent).toContain('Give the secret a name.');
    expect(host.textContent).toContain('Paste the value.');
    expect(document.activeElement).toBe(field('Name'));
    expect(h.calls.some((c) => c.method === 'secret:put')).toBe(false);
  });

  it('flags a bad name as you type and a duplicate before sending', async () => {
    h.vault = [{ name: 'TAKEN', aliases: [], delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true }];
    await openSecrets();
    button('+ Add secret').click();
    await settle();
    type(field('Name'), '1BAD');
    await settle();
    expect(host.textContent).toContain('Letters, digits and _ only');
    type(field('Name'), 'TAKEN');
    await settle();
    expect(host.textContent).toContain('TAKEN already exists');
  });

  it('adds a secret with a typed host resolved by the backend to its connection key', async () => {
    await openSecrets();
    button('+ Add secret').click();
    await settle();
    type(field('Name'), 'OPENAI_API_KEY');
    type(field('Value'), 'sk-test-1234567890');
    const hostInput = q<HTMLInputElement>('input[aria-label="Another host"]')!;
    type(hostInput, 'wsl:Ubuntu-24.04');
    await settle();
    button('Add host').click();
    await settle();
    button('Add secret').click();
    await settle();
    expect(h.calls).toContainEqual({ method: 'secret:resolveHost', payload: { host: 'wsl:Ubuntu-24.04' } });
    const put = h.calls.find((c) => c.method === 'secret:put');
    expect(put?.payload).toMatchObject({ name: 'OPENAI_API_KEY', value: 'sk-test-1234567890', scopes: ['local', 'host:Ubuntu-24.04'] });
    expect(q('[data-sk-editor]')).toBeNull();
    expect(host.textContent).toContain('OPENAI_API_KEY');
  });

  it('keeps the editor open with the server refusal next to Save, and drops the typed value', async () => {
    await openSecrets();
    button('+ Add secret').click();
    await settle();
    type(field('Name'), 'K');
    type(field('Value'), 'sk-test-1234567890');
    h.failNext = 'vault is locked';
    button('Add secret').click();
    await settle();
    expect(q('[data-sk-editor] .save-error')?.textContent).toContain('vault is locked');
    expect(field('Value').value).toBe('');
  });

  it('names a host that still waits for an answer, and asks again without allowing anything', async () => {
    h.vault = [{ name: 'DEV_KEY', aliases: [], delivery: 'auto', scopes: ['hosts:*'], lastUsed: {}, redacted: true }];
    const off = secretConsentStore.subscribe();
    await openSecrets();
    const say = (denied: boolean) => h.handlers.get('secret:waitingChanged')!({
      waiting: [{ connectionKey: 'beagle@buildhost3:22', name: 'DEV_KEY', denied, since: '2026-12-08T10:00:00Z' }] });
    say(false);
    await settle();
    expect(q('[data-testid="secret-waiting"]')!.textContent).toContain('Not on buildhost3 yet: it waits for your answer.');

    h.calls = [];
    h.failNext = 'That host is not connected right now.';
    button('Answer now').click();
    // The host is gone, and its line with it; why nothing was asked is still said.
    h.handlers.get('secret:waitingChanged')!({ waiting: [] });
    await settle();
    expect(h.calls).toEqual([{ method: 'secret:askAgain', payload: { connectionKey: 'beagle@buildhost3:22', name: 'DEV_KEY' } }]);
    expect(byText('[role="alert"]', /not connected right now/)).toBeTruthy();

    h.handlers.get('secret:consentRequested')!({ correlationId: 'c1', connectionKey: 'beagle@buildhost3:22', names: ['DEV_KEY'], timeoutMs: 60_000 });
    key(document.body, 'Escape');
    expect(onClose, 'Escape belongs to the question above Settings').not.toHaveBeenCalled();
    secretConsentStore.close({ correlationId: 'c1' });

    say(true);
    await settle();
    expect(q('[data-testid="secret-waiting"]')!.textContent).toContain('you chose Deny there');
    button('Ask again');

    h.handlers.get('secret:waitingChanged')!({ waiting: [] });
    await settle();
    expect(q('[data-testid="secret-waiting"]')).toBeNull();
    off();
    secretConsentStore.reset();
  });

  it('edits in place: name fixed, value kept unless replaced, Save only once something changed', async () => {
    h.vault = [{ name: 'DEV_KEY', aliases: [], delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true }];
    await openSecrets();
    button('Edit').click();
    await settle();
    const li = q('.sk-item.editing')!;
    expect(li.querySelector('[data-sk-editor]')).not.toBeNull();
    expect(field('Name').disabled).toBe(true);
    expect(button('Save changes').disabled).toBe(true);
    type(field('Description'), 'dev only');
    await settle();
    expect(button('Save changes').disabled).toBe(false);
    button('Save changes').click();
    await settle();
    const update = h.calls.find((c) => c.method === 'secret:update');
    expect(update?.payload).toMatchObject({ name: 'DEV_KEY', description: 'dev only' });
    expect(update?.payload).not.toHaveProperty('value');
  });

  it('leads an edit with the hidden stored value and a primary Replace value that focuses the new field', async () => {
    const threeDaysAgo = new Date(Date.now() - 3 * 86_400_000 - 60_000).toISOString();
    h.vault = [{ name: 'DEV_KEY', aliases: [], delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true, createdAt: threeDaysAgo, updatedAt: threeDaysAgo }];
    await openSecrets();
    button('Edit').click();
    await settle();
    const block = q('[data-sk-editor] .value-block')!;
    expect(block).not.toBeNull();
    // First thing in the panel, above the (fixed) name.
    expect(block.compareDocumentPosition(field('Name')) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(block.textContent).toContain('Stored, set 3 days ago');
    const replace = button('Replace value');
    expect(replace.classList.contains('sk-btn-primary')).toBe(true);
    replace.click();
    await settle();
    expect(document.activeElement).toBe(field('New value'));
    expect(field('New value').type).toBe('password');
    type(field('New value'), 'sk-new-0987654321');
    await settle();
    button('Save changes').click();
    await settle();
    // A new value goes out in one secret:put (the store's rule); a metadata-only edit is secret:update.
    const put = h.calls.find((c) => c.method === 'secret:put');
    expect(put?.payload).toMatchObject({ name: 'DEV_KEY', value: 'sk-new-0987654321' });
    expect(h.calls.some((c) => c.method === 'secret:update')).toBe(false);
  });

  it('Keep current value hides the field, puts focus back on Replace value, and sends no value', async () => {
    h.vault = [{ name: 'DEV_KEY', aliases: [], delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true }];
    await openSecrets();
    button('Edit').click();
    await settle();
    // No timestamp from the vault: the row still says the value is stored, and nothing more.
    expect(q('[data-sk-editor] .value-block')?.textContent).toContain('Stored');
    expect(q('[data-sk-editor] .value-block')?.textContent).not.toContain('set ');
    button('Replace value').click();
    await settle();
    type(field('New value'), 'typed-then-abandoned');
    button('Keep current value').click();
    await settle();
    expect(byText('label', /^New value/)).toBeUndefined();
    expect(document.activeElement).toBe(button('Replace value'));
    type(field('Description'), 'dev only');
    await settle();
    button('Save changes').click();
    await settle();
    const update = h.calls.find((c) => c.method === 'secret:update');
    expect(update?.payload).toMatchObject({ name: 'DEV_KEY', description: 'dev only' });
    expect(update?.payload).not.toHaveProperty('value');
    expect(h.calls.some((c) => c.method === 'secret:put')).toBe(false);
  });

  it('an edit saved without a new value says "Saved — value unchanged" where it can be seen', async () => {
    h.vault = [{ name: 'RELEASES_REPO_TOKEN', aliases: [], delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true }];
    await openSecrets();
    button('Edit').click();
    await settle();
    type(field('Description'), 'release uploads');
    await settle();
    button('Save changes').click();
    await settle();
    expect(q('[data-testid="collection-saved"]')?.textContent).toBe('RELEASES_REPO_TOKEN: Saved — value unchanged');
    expect(h.calls.find((c) => c.method === 'secret:update')?.payload).not.toHaveProperty('value');

    // Replacing it says so instead.
    button('Edit').click();
    await settle();
    expect(q('[data-testid="collection-saved"]')).toBeNull(); // the old result goes when a new edit opens
    button('Replace value').click();
    await settle();
    type(field('New value'), 'ghp_rotated-1234567890');
    await settle();
    button('Save changes').click();
    await settle();
    expect(q('[data-testid="collection-saved"]')?.textContent).toBe('RELEASES_REPO_TOKEN: Saved — value replaced');
  });

  it('a paste in the edit panel while the value is hidden opens the field with the paste in it', async () => {
    h.vault = [{ name: 'RELEASES_REPO_TOKEN', aliases: [], delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true }];
    await openSecrets();
    button('Edit').click();
    await settle();
    const replace = button('Replace value');
    replace.focus();
    const paste = new Event('paste', { bubbles: true, cancelable: true }) as ClipboardEvent;
    Object.defineProperty(paste, 'clipboardData', { value: { getData: (t: string) => (t === 'text/plain' ? 'ghp_pasted-0987654321\n' : '') } });
    replace.dispatchEvent(paste);
    await settle();
    expect(paste.defaultPrevented).toBe(true);
    expect(field('New value').value).toBe('ghp_pasted-0987654321');
    expect(document.activeElement).toBe(field('New value'));
    button('Save changes').click();
    await settle();
    expect(h.calls.find((c) => c.method === 'secret:put')?.payload).toMatchObject({ name: 'RELEASES_REPO_TOKEN', value: 'ghp_pasted-0987654321' });
    expect(q('[data-testid="collection-saved"]')?.textContent).toBe('RELEASES_REPO_TOKEN: Saved — value replaced');
  });

  it('a paste into another field of the edit panel stays in that field', async () => {
    h.vault = [{ name: 'RELEASES_REPO_TOKEN', aliases: [], delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true }];
    await openSecrets();
    button('Edit').click();
    await settle();
    const paste = new Event('paste', { bubbles: true, cancelable: true }) as ClipboardEvent;
    Object.defineProperty(paste, 'clipboardData', { value: { getData: () => 'for the description' } });
    field('Description').dispatchEvent(paste);
    await settle();
    expect(paste.defaultPrevented).toBe(false);
    expect(byText('label', /^New value/)).toBeUndefined();
  });

  it('edits aliases as chips: Enter adds, × removes, typed text is kept on save, and they go out as a list', async () => {
    h.vault = [{ name: 'ANTHROPIC_API_KEY', aliases: ['OLD_NAME'], delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true }];
    await openSecrets();
    expect(host.textContent).toContain('OLD_NAME');
    button('Edit').click();
    await settle();
    expect(byText('label', /^Variable name/)).toBeUndefined();
    expect(host.textContent).toContain('Also set as these environment variables, for projects that expect a different name.');
    const box = field('Aliases');
    type(box, 'CLAUDE_API_KEY');
    key(box, 'Enter');
    await settle();
    expect(q('[aria-label="Remove alias CLAUDE_API_KEY"]')).not.toBeNull();
    expect(box.value).toBe('');
    // Enter adds the alias; it does not submit the editor.
    expect(h.calls.some((c) => c.method === 'secret:update')).toBe(false);

    q<HTMLButtonElement>('[aria-label="Remove alias OLD_NAME"]')!.click();
    await settle();
    expect(q('[aria-label="Remove alias OLD_NAME"]')).toBeNull();

    // Typed but not yet added when Save is pressed: kept, not dropped.
    type(field('Aliases'), 'ANTHROPIC_KEY');
    await settle();
    button('Save changes').click();
    await settle();
    const update = h.calls.find((c) => c.method === 'secret:update');
    expect(update?.payload).toMatchObject({ name: 'ANTHROPIC_API_KEY', aliases: ['CLAUDE_API_KEY', 'ANTHROPIC_KEY'] });
    expect(update?.payload).not.toHaveProperty('envName');
  });

  it('flags an alias that is not a variable name before sending', async () => {
    await openSecrets();
    button('+ Add secret').click();
    await settle();
    type(field('Name'), 'K_NAME');
    type(field('Value'), 'sk-test-1234567890');
    const box = field('Aliases');
    type(box, '1BAD');
    key(box, 'Enter');
    await settle();
    button('Add secret').click();
    await settle();
    expect(host.textContent).toContain('Not a valid environment variable name: 1BAD.');
    expect(h.calls.some((c) => c.method === 'secret:put')).toBe(false);
  });

  it('asks before deleting, with focus on Keep, then deletes', async () => {
    h.vault = [{ name: 'DEV_KEY', aliases: [], delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true }];
    await openSecrets();
    button('Delete').click();
    await settle();
    expect(q('[data-sk-confirm]')?.textContent).toContain('Delete DEV_KEY?');
    expect(document.activeElement?.textContent?.trim()).toBe('Keep');
    key(document.activeElement!, 'Escape');
    await settle();
    expect(q('[data-sk-confirm]')).toBeNull();
    expect(onClose).not.toHaveBeenCalled();
    button('Delete').click();
    await settle();
    (byText('[data-sk-confirm] button', 'Delete') as HTMLButtonElement).click();
    await settle();
    expect(h.calls.some((c) => c.method === 'secret:delete' && c.payload?.name === 'DEV_KEY')).toBe(true);
    expect(host.textContent).toContain('No secrets yet');
  });
});

describe('unsaved changes', () => {
  async function startTyping() {
    await openSecrets();
    button('+ Add secret').click();
    await settle();
    type(field('Name'), 'HALF_DONE');
    await settle();
  }

  it('Escape in a changed editor asks instead of closing Settings', async () => {
    await startTyping();
    key(field('Name'), 'Escape');
    await settle();
    expect(onClose).not.toHaveBeenCalled();
    expect(host.textContent).toContain('Discard your changes to the new secret?');
    button('Keep editing').click();
    await settle();
    expect(field('Name').value).toBe('HALF_DONE');
  });

  it('closing or switching page with changes asks first; Discard then goes', async () => {
    await startTyping();
    (q('button[aria-label="Close settings"]') as HTMLButtonElement).click();
    await settle();
    expect(onClose).not.toHaveBeenCalled();
    expect(q('.leave-bar')?.textContent).toContain('the new secret');
    button('Discard changes').click();
    await settle();
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('a click on the backdrop never closes Settings or drops what was typed', async () => {
    await startTyping();
    const overlay = q('.overlay')!;
    overlay.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    await settle();
    expect(onClose).not.toHaveBeenCalled();
    expect(q('.leave-bar')).toBeNull();
    expect(field('Name').value).toBe('HALF_DONE');
    // Not even an untouched screen: the backdrop is not a close control.
    key(field('Name'), 'Escape');
    await settle();
    button('Discard').click();
    await settle();
    overlay.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    await settle();
    expect(onClose).not.toHaveBeenCalled();
  });

  it('an untouched editor never asks', async () => {
    await openSecrets();
    button('+ Add secret').click();
    await settle();
    (q('button[aria-label="Close settings"]') as HTMLButtonElement).click();
    await settle();
    expect(onClose).toHaveBeenCalledTimes(1);
  });
});

describe('scalar settings', () => {
  it('a segmented choice is one tab stop and follows the arrow keys', async () => {
    settingsDialog.open({ category: 'privacy' });
    await settle();
    const group = qa('[role="radiogroup"]')[0];
    const radios = [...group.querySelectorAll<HTMLButtonElement>('[role="radio"]')];
    expect(radios.filter((r) => r.tabIndex === 0)).toHaveLength(1);
    const before = settingsStore.clipboardWrite;
    key(radios.find((r) => r.tabIndex === 0)!, 'ArrowRight');
    await settle();
    expect(settingsStore.clipboardWrite).not.toBe(before);
    settingsStore.setClipboardWrite('allow');
  });

  it('a changed setting shows a reset that puts the default back', async () => {
    settingsDialog.open({ category: 'general' });
    await settle();
    settingsStore.setInputPosition('top');
    await settle();
    const reset = q('button[aria-label^="Reset Command input position"]') as HTMLButtonElement;
    expect(reset).not.toBeNull();
    reset.click();
    await settle();
    expect(settingsStore.inputPosition).toBe('bottom');
  });

  it('the browser profile is offered where there is one, and a chosen one that is gone is still shown', async () => {
    const select = () => q<HTMLSelectElement>('[data-testid="settings-browser-profile"]');
    settingsDialog.open({ category: 'general' });
    await settle();
    expect(select()).toBeNull();

    h.profiles = [{ value: 'chrome|Profile 3', browser: 'Chrome', name: 'Work' }];
    await browserProfiles.refresh();
    await settle();
    expect([...select()!.options].map((o) => o.text)).toEqual(['System default', 'Chrome: Work']);
    select()!.value = 'chrome|Profile 3';
    select()!.dispatchEvent(new Event('change', { bubbles: true }));
    expect(browserProfile.value).toBe('chrome|Profile 3');

    h.profiles = [];
    await browserProfiles.refresh();
    await settle();
    expect(select()!.selectedOptions[0].text).toBe('Not on this computer');
    browserProfile.reset();
  });

  it('on/off settings are switches', async () => {
    settingsDialog.open({ category: 'general' });
    await settle();
    expect(qa('[role="switch"]').length).toBeGreaterThanOrEqual(2);
  });
});

describe('usage statistics in Privacy', () => {
  const backendSays = (over: Partial<TelemetryStatus>) => telemetryStore._setStatus({
    mode: 'disabled', reason: null, dryRun: false, collectorLive: false, endpoint: 'https://x/', installId: null,
    decidedAt: null, queued: 0, schemaVersion: 1, ...over,
  });

  it('a build that does not offer them shows nothing of them, and keeps the clipboard settings', async () => {
    settingsDialog.open({ category: 'privacy' });
    await settle();
    backendSays({ reason: 'unavailable' });
    await settle();
    expect(host.textContent).not.toMatch(/usage statistics/i);
    expect(q('[data-testid="telemetry-settings-log"]')).toBeNull();
    expect(q('[data-testid="telemetry-delete"]')).toBeNull();
    expect(host.textContent).toContain('Programs setting the clipboard');
    expect(host.textContent).toContain('Send feedback');
  });

  it('a build that offers them shows the setting', async () => {
    settingsDialog.open({ category: 'privacy' });
    await settle();
    backendSays({ mode: 'off' });
    await settle();
    expect(host.textContent).toContain('Send usage statistics');
  });
});
