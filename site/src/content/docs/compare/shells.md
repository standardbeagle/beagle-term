---
title: BeagleTerm and shells
description: "BeagleTerm is a terminal, not a shell. It hosts PowerShell with a bash layer and runs any other shell in a tile. See how that compares with Nushell and fish."
head:
  - tag: title
    content: "BeagleTerm vs PowerShell, Nushell and fish: shells compared"
---

BeagleTerm does not replace your shell. Its default session is PowerShell with PsBash, a bash-to-PowerShell transpiler, and any other shell runs in a terminal tile.

| Shell | Notes |
| --- | --- |
| PowerShell (7.6) | Object pipeline. Remoting over SSH is built in. This is the engine BeagleTerm hosts. |
| Nushell (0.116) | Structured data pipelines in a new language. Not bash compatible. |
| fish (4.9) | Friendly interactive shell. Not POSIX compatible. |
| bash | The shell most scripts target. |

## What BeagleTerm adds

- Bash and PowerShell on one prompt, because each line is tried as bash first. See [Cross-platform bash](../../guide/features/bash/).
- Object pipelines are rendered as interactive widgets. See [Live output](../../guide/features/live-output/).
- The shell runs on the host that serves the session, so the same syntax works on Windows, WSL, and SSH.

## What it does not do

- It does not run arbitrary bash scripts with full fidelity. Coverage depends on the PsBash version.
- `.bashrc` is not read; use `~/.psbashrc`.
- If you live in Nushell or fish, open them in a terminal tile with `/x nu` or `/x fish`. You get persistence and the dock, but not the object widgets.
