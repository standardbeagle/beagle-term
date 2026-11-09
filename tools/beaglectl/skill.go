package main

import (
	"fmt"
	"io"
	"os"
	"path/filepath"
	"time"
)

// cmdSkill implements `beaglectl skill print|install`.
//
// The skill is a Claude Code SKILL.md that tells an agent what beaglectl can do and the order to use
// the verbs in. install writes it to ~/.claude/skills/beaglectl/SKILL.md (or ./.claude/skills/… with
// --project). Like `hooks install` it saves the previous file first and supports --dry-run.
func cmdSkill(args []string) {
	const usage = "Usage: beaglectl skill print\n       beaglectl skill install [--dry-run] [--project]"
	if len(args) == 0 {
		fatal(usage)
	}
	switch args[0] {
	case "print":
		fmt.Print(skillText)
	case "install":
		project := hasFlag(args[1:], "--project")
		base, err := os.UserHomeDir()
		if project {
			base, err = os.Getwd()
		}
		if err != nil {
			fatal(err.Error())
		}
		if err := installSkill(base, hasFlag(args[1:], "--dry-run"), time.Now(), os.Stdout); err != nil {
			fatal(err.Error())
		}
	default:
		fatal(usage)
	}
}

// installSkill writes the skill under base/.claude/skills/beaglectl. `now` stamps the backup name.
func installSkill(base string, dry bool, now time.Time, out io.Writer) error {
	path := filepath.Join(base, ".claude", "skills", "beaglectl", "SKILL.md")
	existing, err := os.ReadFile(path)
	if err != nil && !os.IsNotExist(err) {
		return err
	}
	if string(existing) == skillText {
		fmt.Fprintf(out, "The beaglectl skill is already installed (%s). Nothing to do.\n", path)
		return nil
	}
	if dry {
		fmt.Fprintf(out, "# dry run: would write %s\n%s", path, skillText)
		return nil
	}
	if err := os.MkdirAll(filepath.Dir(path), 0o755); err != nil {
		return err
	}
	if len(existing) > 0 {
		backup := path + ".beagle-bak-" + now.Format("20060102-150405")
		if err := os.WriteFile(backup, existing, 0o600); err != nil {
			return fmt.Errorf("could not save a backup, so nothing was changed: %w", err)
		}
		fmt.Fprintf(out, "Saved the previous file as %s\n", backup)
	}
	if err := os.WriteFile(path, []byte(skillText), 0o644); err != nil {
		return err
	}
	fmt.Fprintf(out, "Installed the beaglectl skill at %s\n", path)
	return nil
}

const skillText = `---
name: beaglectl
description: Drive BeagleTerm terminals from the command line - list what every terminal is doing, read a screen, type into one, wait for a state, run a command that outlives you. Use when you need to start, watch or answer another terminal or agent in BeagleTerm.
---

# beaglectl

beaglectl talks to the BeagleTerm session server, so it works with the window closed and on any host
you can reach. Every command takes ` + "`--host wsl://[Distro]`" + ` or ` + "`--host ssh://[user@]host[:port]`" + ` (or BEAGLE_HOST).
Output is JSON unless a command says otherwise; the exit status carries the outcome.

## Find a terminal

    beaglectl term list                 # every live terminal and its state
    beaglectl term list --needs-input   # only the ones waiting on a person

State is one of needs-input, working, idle, exited. Ids are the processId values this prints.

## Drive it

    beaglectl term read <id>                     # the visible screen as text
    beaglectl term send <id> "text" --enter      # type, then press Enter
    beaglectl term key <id> esc                  # keys: enter esc tab up down ctrl-c ...
    beaglectl term wait <id> --until idle --timeout 120
    beaglectl term kill <id>
    beaglectl term rename <id> "build"          # the tab's label; needs the window running
    beaglectl term split <id>                   # show it beside the foreground terminal (--off closes)

To answer an interactive program: send or key, then ` + "`term wait --after-change`" + `, then read. If a call is
refused because another client holds the terminal, say so rather than forcing it.

wait exits 0 when the state is reached, 124 on timeout, 125 when there is no such terminal.

## Run something that outlives you

    beaglectl op start --cwd <dir> --wait -- <cmd> [args]   # mirrors the command's exit code
    beaglectl op list --running
    beaglectl op get <id>
    beaglectl op wait <id> --timeout 300
    beaglectl op cancel <id>

## Say what you are doing

Inside a terminal BeagleTerm started, an agent hook can report its state so the dock and the status
bar show it: ` + "`beaglectl activity report --state needs-input|working|idle`" + ` (uses BEAGLE_PROCESS_ID).
` + "`beaglectl hooks install claude`" + ` wires that up for you.

## As MCP tools

    claude mcp add beagleterm -- beaglectl mcp

exposes the same verbs as tools (terminal_list, terminal_read, terminal_send, terminal_key,
terminal_wait, terminal_kill, run_command, operation_*) plus PowerShell objects as JSON.
`
