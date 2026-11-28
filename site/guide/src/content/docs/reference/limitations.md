---
title: Limitations
description: What BeagleTerm does not do today.
---

Read this before you depend on it.

## Platforms

- The client is Windows 11 x64. macOS and Linux build from source with no installer and no acceptance testing.
- Remote hosts must be Linux x64.
- Raw `ssh://` and `docker://` connections have no session server, so persistence, port forwarding, the file tree, and git panels do not apply.

## Files and ports

- No mounted file share, no SFTP browser, and no directory download.
- `/upload` is capped at 50 MiB per file. Daemon file operations are capped at 50 MB.
- Port forwarding covers SSH workspaces only, TCP only, and ends when the window closes.

## Persistence

- A running process does not survive a daemon restart. The in-app update restart stops the local daemon.

## Interface

- Object tables do not sort or filter.
- Git DAG and blame panels do not persist across a restart.
- Several widget kinds named in the type definitions have no renderer yet.

## Terminal emulator

- OSC 52 clipboard writes are discarded.
- OSC 133 prompt marks are not interpreted.
- No DCS handling, so no Sixel.
- OSC 10/11/12 colour queries return fixed replies when the program set no colour.

## Distribution

- No delta updates, no Authenticode signature, and no self-update outside Windows.
- Syntax coverage of the bash layer depends on the PsBash build.
