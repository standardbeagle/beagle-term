package main

import (
	"fmt"
	"strings"
)

// cmdHooks implements `beaglectl hooks print <claude|codex|gemini>`.
//
// It PRINTS config and never writes it: the config lives in the user's own CLI settings, which this
// tool has no business editing. Every hook below reports in-band — an OSC sequence written to the
// controlling terminal — so it works over SSH/WSL with nothing installed on the host. See
// docs/guides/ai-cli-hooks.md for the sequences and why.
func cmdHooks(args []string) {
	if len(args) < 2 || args[0] != "print" {
		fatal("Usage: beaglectl hooks print <claude|codex|gemini>")
	}
	text, ok := hookConfig(strings.ToLower(args[1]))
	if !ok {
		fatal(fmt.Sprintf("unknown AI CLI %q (known: claude, codex, gemini)", args[1]))
	}
	fmt.Print(text)
}

func hookConfig(cli string) (string, bool) {
	switch cli {
	case "claude":
		return `# Claude Code — merge into ~/.claude/settings.json (or .claude/settings.json in a project).
# UserPromptSubmit -> working, Notification -> needs-input (with Claude's message), Stop -> idle.
# Needs a controlling terminal (/dev/tty): macOS, Linux, WSL, SSH. For Claude on native Windows use
# 'beaglectl activity report --state ...' instead (it reads BEAGLE_PROCESS_ID).
{
  "hooks": {
    "UserPromptSubmit": [
      { "hooks": [ { "type": "command",
        "command": "printf '\\033]1337;BeagleState=working\\007' > /dev/tty" } ] }
    ],
    "Notification": [
      { "hooks": [ { "type": "command",
        "command": "msg=$(sed -n 's/.*\"message\" *: *\"\\([^\"]*\\)\".*/\\1/p' | head -c 160); printf '\\033]1337;BeagleState=needs-input;%s\\007' \"${msg:-Claude needs your input}\" > /dev/tty" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command",
        "command": "printf '\\033]1337;BeagleState=idle\\007' > /dev/tty" } ] }
    ]
  }
}
`, true
	case "codex":
		return `# Codex CLI — add to ~/.codex/config.toml.
# Codex runs this program with a JSON event as its last argument when a turn completes.
notify = ["sh", "-c", "printf '\\033]1337;BeagleState=idle\\007\\033]777;notify;Codex;Turn complete\\007' > /dev/tty"]
`, true
	case "gemini":
		return `# Gemini CLI — merge into ~/.gemini/settings.json.
# Hook event names have changed between Gemini CLI releases: check 'gemini --help' / its docs for the
# version you run, and keep the command, which is the part BeagleTerm cares about.
{
  "hooks": {
    "Notification": [
      { "hooks": [ { "type": "command",
        "command": "printf '\\033]1337;BeagleState=needs-input;Gemini needs your input\\007' > /dev/tty" } ] }
    ],
    "AfterAgent": [
      { "hooks": [ { "type": "command",
        "command": "printf '\\033]1337;BeagleState=idle\\007' > /dev/tty" } ] }
    ]
  }
}
`, true
	}
	return "", false
}
