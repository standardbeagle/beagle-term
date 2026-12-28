/**
 * The options of a PowerShell remoting (psremote) profile, as the form edits them.
 *
 * They are stored as a URI query string in the profile's `authMethod` column — the same string
 * the backend reads with `PsRemoteTransportConfig.WithOptions`, which is the one parser and the
 * one validator (it refuses CredSSP, unknown keys, and insecure options without `ssl=1`). This
 * module only translates between that string and form fields; it decides nothing.
 */
export type PsRemoteTransportChoice = 'auto' | 'wsman' | 'ssh';
export type PsRemoteAuth = 'default' | 'negotiate' | 'kerberos';
export type PsRemoteCredentialChoice = 'default' | 'prompt' | 'secret';
export type PsRemoteProxyChoice = 'default' | 'none' | 'ie' | 'winhttp' | 'auto';

export interface PsRemoteOptions {
  transport: PsRemoteTransportChoice;
  ssl: boolean;
  configuration: string;
  auth: PsRemoteAuth;
  credential: PsRemoteCredentialChoice;
  /** The BeagleTerm secret holding the password, when `credential` is `secret`. */
  secretName: string;
  skipCa: boolean;
  skipCn: boolean;
  skipRevocation: boolean;
  openTimeout: string;
  operationTimeout: string;
  /** Seconds the host should keep the session after a lost connection; empty for BeagleTerm's 24 hours. */
  idleTimeout: string;
  proxy: PsRemoteProxyChoice;
  keyFile: string;
}

export function defaultPsRemoteOptions(): PsRemoteOptions {
  return {
    transport: 'auto',
    ssl: false,
    configuration: '',
    auth: 'default',
    credential: 'default',
    secretName: '',
    skipCa: false,
    skipCn: false,
    skipRevocation: false,
    openTimeout: '',
    operationTimeout: '',
    idleTimeout: '',
    proxy: 'default',
    keyFile: ''
  };
}

/** How long to ask a host to keep a session, as the form offers it. A length set in the URI by hand is added by the form. */
export const IDLE_TIMEOUT_CHOICES: { value: string; label: string }[] = [
  { value: '', label: '24 hours (default)' },
  { value: '7200', label: '2 hours' },
  { value: '28800', label: '8 hours' },
  { value: '259200', label: '3 days' },
  { value: '604800', label: '7 days' }
];

/**
 * Whether two connection keys (`psremote:<transport>:<user>@<host>:<port>[/<endpoint>]`, both from the backend) are
 * the same endpoint of the same computer. A connection typed by hand and a saved one differ in their URIs and not in
 * this. Windows reads all of it without regard to case, and Microsoft.PowerShell is the endpoint of a key naming none.
 */
export function sameRemoteEndpoint(a: string | undefined | null, b: string | undefined | null): boolean {
  const normal = (key: string) => key.toLowerCase().replace(/\/microsoft\.powershell$/, '');
  return !!a && !!b && normal(a) === normal(b);
}

/** True when the options turn off any certificate check: the form labels this insecure. */
export function skipsCertificateChecks(o: PsRemoteOptions): boolean {
  return o.ssl && (o.skipCa || o.skipCn || o.skipRevocation);
}

export function parsePsRemoteOptions(query: string | undefined | null): PsRemoteOptions {
  const o = defaultPsRemoteOptions();
  if (!query) return o;
  const params = new URLSearchParams(query.startsWith('?') ? query.slice(1) : query);
  const flag = (k: string) => params.get(k) === '1' || params.get(k)?.toLowerCase() === 'true';
  const transport = params.get('transport')?.toLowerCase();
  if (transport === 'wsman' || transport === 'ssh') o.transport = transport;
  o.ssl = flag('ssl');
  o.configuration = params.get('configuration') ?? '';
  const auth = params.get('auth')?.toLowerCase();
  if (auth === 'negotiate' || auth === 'kerberos') o.auth = auth;
  const credential = params.get('credential') ?? '';
  if (credential === 'prompt') o.credential = 'prompt';
  else if (credential.startsWith('secret:')) {
    o.credential = 'secret';
    o.secretName = credential.slice('secret:'.length);
  }
  o.skipCa = flag('skipca');
  o.skipCn = flag('skipcn');
  o.skipRevocation = flag('skiprevocation');
  o.openTimeout = params.get('opentimeout') ?? '';
  o.operationTimeout = params.get('operationtimeout') ?? '';
  o.idleTimeout = params.get('idletimeout') ?? '';
  const proxy = params.get('proxy')?.toLowerCase();
  if (proxy === 'none' || proxy === 'ie' || proxy === 'winhttp' || proxy === 'auto') o.proxy = proxy;
  o.keyFile = params.get('keyfile') ?? '';
  return o;
}

/**
 * The query string for the options, with only what differs from the defaults and only what the
 * chosen transport uses (the backend refuses a WSMan option on an SSH profile and vice versa).
 */
export function buildPsRemoteOptions(o: PsRemoteOptions): string {
  const params = new URLSearchParams();
  if (o.transport !== 'auto') params.set('transport', o.transport);
  const wsman = o.transport !== 'ssh';
  if (wsman) {
    if (o.ssl) params.set('ssl', '1');
    if (o.ssl && o.skipCa) params.set('skipca', '1');
    if (o.ssl && o.skipCn) params.set('skipcn', '1');
    if (o.ssl && o.skipRevocation) params.set('skiprevocation', '1');
    if (o.configuration.trim()) params.set('configuration', o.configuration.trim());
    if (o.auth !== 'default') params.set('auth', o.auth);
    if (o.credential === 'prompt') params.set('credential', 'prompt');
    if (o.credential === 'secret' && o.secretName.trim()) params.set('credential', `secret:${o.secretName.trim()}`);
    if (o.openTimeout.trim()) params.set('opentimeout', o.openTimeout.trim());
    if (o.operationTimeout.trim()) params.set('operationtimeout', o.operationTimeout.trim());
    if (o.idleTimeout.trim()) params.set('idletimeout', o.idleTimeout.trim());
    if (o.proxy !== 'default') params.set('proxy', o.proxy);
  }
  if (o.transport === 'ssh' && o.keyFile.trim()) params.set('keyfile', o.keyFile.trim());
  return params.toString();
}
