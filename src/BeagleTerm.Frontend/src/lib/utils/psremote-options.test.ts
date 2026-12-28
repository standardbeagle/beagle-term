import { describe, expect, it } from 'vitest';
import {
  buildPsRemoteOptions,
  defaultPsRemoteOptions,
  parsePsRemoteOptions,
  skipsCertificateChecks
} from './psremote-options';
import { uriHost } from './source';

describe('psremote profile options', () => {
  it('defaults to nothing: WSMan on Windows, Negotiate as the current user, HTTP', () => {
    expect(buildPsRemoteOptions(defaultPsRemoteOptions())).toBe('');
    expect(parsePsRemoteOptions('')).toEqual(defaultPsRemoteOptions());
  });

  it('round-trips every WSMan option', () => {
    const query =
      'transport=wsman&ssl=1&skipca=1&configuration=JEA.Ops&auth=kerberos&credential=secret%3AOPS_PW&opentimeout=20&operationtimeout=600&idletimeout=259200&proxy=winhttp';
    const parsed = parsePsRemoteOptions(query);
    expect(parsed).toMatchObject({
      transport: 'wsman',
      ssl: true,
      skipCa: true,
      skipCn: false,
      configuration: 'JEA.Ops',
      auth: 'kerberos',
      credential: 'secret',
      secretName: 'OPS_PW',
      openTimeout: '20',
      operationTimeout: '600',
      idleTimeout: '259200',
      proxy: 'winhttp'
    });
    expect(parsePsRemoteOptions(buildPsRemoteOptions(parsed))).toEqual(parsed);
    expect(skipsCertificateChecks(parsed)).toBe(true);
  });

  it('never writes a certificate opt-out without TLS', () => {
    const o = { ...defaultPsRemoteOptions(), skipCa: true, skipCn: true };
    expect(buildPsRemoteOptions(o)).toBe('');
    expect(skipsCertificateChecks(o)).toBe(false);
  });

  it('writes only what the SSH transport uses', () => {
    const o = { ...defaultPsRemoteOptions(), transport: 'ssh' as const, ssl: true, configuration: 'X', idleTimeout: '7200', credential: 'prompt' as const, keyFile: '~/.ssh/id_ed25519' };
    expect(buildPsRemoteOptions(o)).toBe('transport=ssh&keyfile=%7E%2F.ssh%2Fid_ed25519');
  });

  it('labels a psremote tab with its host, not its options', () => {
    expect(uriHost('psremote://ops@srv01:5986?transport=wsman&ssl=1')).toBe('ops@srv01:5986');
    expect(uriHost('wsl://Ubuntu')).toBe('Ubuntu');
  });
});
