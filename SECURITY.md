# Security policy

## Reporting a vulnerability

Please report vulnerabilities privately. Do not open a public issue.

Use GitHub's private vulnerability reporting for this repository (Security tab, then "Report a vulnerability"). If that option is unavailable, open an issue that asks for a private contact, without any details of the vulnerability.

Include the affected version or commit, the steps to reproduce, and what an attacker gains. You can expect an acknowledgement within a few days. There is no bug bounty.

## Threat model

The session server runs with the connecting user's uid and is reachable over SSH-forwarded sockets, so an authenticated client is the threat model. Reports about what an authenticated client can do beyond the daemon user's own permissions are in scope.

Known design boundaries, which are not vulnerabilities by themselves:

- `file.*` operations browse the whole host as the daemon's user. They reject `..` and cap `file.read` and writes at 50 MB, but they are not path-contained. Ranged reads (`file.serve`, used for downloads) have no file-size limit. Git operations are contained to their repository.
- Port forwards bind to `127.0.0.1` only.
- Updates are fetched over https. The release feed carries an ECDSA P-256 signature verified against a public key pinned in the app, and Velopack checks each package against the SHA-256 in the signed feed. Packages are not Authenticode-signed yet.
- SSH host keys follow trust-on-first-use against the standard `~/.ssh/known_hosts`; a changed key is refused.

## Supported versions

Only the latest release receives fixes.
