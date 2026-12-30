package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"time"
)

// cmdHooks implements `bctl hooks print|install <claude|codex|gemini>`.
//
// print writes the config to stdout and touches nothing. install merges it into the CLI's own settings
// file: it keeps everything already there, skips events that already report to BeagleTerm, saves the
// previous file as <name>.beagle-bak-<time> before it writes, and with --dry-run shows the result
// without writing. Every hook reports in-band — an OSC sequence written to the controlling terminal —
// so it works over SSH/WSL with nothing installed on the host. See docs/guides/ai-cli-hooks.md.
func cmdHooks(args []string) {
	const usage = "Usage: bctl hooks print <claude|codex|gemini>\n       bctl hooks install <claude|codex|gemini> [--dry-run] [--project]"
	if len(args) < 2 {
		fatal(usage)
	}
	cli := strings.ToLower(args[1])
	text, ok := hookConfig(cli)
	if !ok {
		fatal(fmt.Sprintf("unknown AI CLI %q (known: claude, codex, gemini)", args[1]))
	}
	switch args[0] {
	case "print":
		fmt.Print(text)
	case "install":
		dry := hasFlag(args[2:], "--dry-run")
		base, err := os.UserHomeDir()
		if hasFlag(args[2:], "--project") {
			base, err = os.Getwd()
		}
		if err != nil {
			fatal(err.Error())
		}
		if err := installHooks(cli, base, hasFlag(args[2:], "--project"), dry, time.Now(), os.Stdout); err != nil {
			fatal(err.Error())
		}
	default:
		fatal(usage)
	}
}

// hookSettingsPath is where each CLI keeps the file the hooks go in. A project install is only
// meaningful for the CLIs that read a per-project file.
func hookSettingsPath(cli, base string, project bool) (string, error) {
	switch cli {
	case "claude":
		// base is the home directory, or the project directory with --project.
		return filepath.Join(base, ".claude", "settings.json"), nil
	case "gemini":
		return filepath.Join(base, ".gemini", "settings.json"), nil
	case "codex":
		if project {
			return "", fmt.Errorf("codex has no per-project config; run without --project")
		}
		return filepath.Join(base, ".codex", "config.toml"), nil
	}
	return "", fmt.Errorf("unknown AI CLI %q", cli)
}

const hookMarker = "BeagleState"

// resumeHookMarker marks the SessionStart hook as ours: it reports with bctl, not a BeagleState printf.
const resumeHookMarker = cliName + " resume claude-hook"

// resumeHookCommand is that hook's command, and legacyResumeHookCommand the same hook as an older
// release wrote it, naming beaglectl: an install over it rewrites it to bctl.
const (
	resumeHookCommand       = "command -v " + cliName + " >/dev/null 2>&1 && " + cliName + " resume claude-hook; true"
	legacyResumeHookCommand = "command -v " + legacyCLIName + " >/dev/null 2>&1 && " + legacyCLIName + " resume claude-hook; true"
)

// installHooks merges the hooks into the CLI's settings under base. `now` stamps the backup name.
func installHooks(cli, base string, project, dry bool, now time.Time, out io.Writer) error {
	path, err := hookSettingsPath(cli, base, project)
	if err != nil {
		return err
	}
	existing, err := os.ReadFile(path)
	if err != nil && !os.IsNotExist(err) {
		return err
	}
	snippet, _ := hookConfig(cli)

	var merged []byte
	var added []string
	if cli == "codex" {
		var m string
		m, added, err = mergeCodexHooks(string(existing), snippet)
		merged = []byte(m)
	} else {
		merged, added, err = mergeJSONHooks(existing, snippet)
	}
	if err != nil {
		return fmt.Errorf("%s: %w", path, err)
	}
	if len(added) == 0 {
		fmt.Fprintf(out, "%s already reports to BeagleTerm (%s). Nothing to do.\n", cli, path)
		return nil
	}
	if dry {
		fmt.Fprintf(out, "# dry run: would write %s (adding %s)\n%s", path, strings.Join(added, ", "), merged)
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
	if err := os.WriteFile(path, merged, 0o644); err != nil {
		return err
	}
	fmt.Fprintf(out, "Added %s to %s\n", strings.Join(added, ", "), path)
	return nil
}

// jsonSnippet is hookConfig's text with the leading comment lines removed.
func jsonSnippet(snippet string) []byte {
	var b strings.Builder
	for _, l := range strings.Split(snippet, "\n") {
		if !strings.HasPrefix(strings.TrimSpace(l), "#") {
			b.WriteString(l + "\n")
		}
	}
	return []byte(b.String())
}

// mergeJSONHooks adds each event of the snippet that existing does not already report on. Anything
// else in the file is kept, as is an event's other hooks; the file is rewritten as indented JSON.
func mergeJSONHooks(existing []byte, snippet string) ([]byte, []string, error) {
	var want struct {
		Hooks map[string][]any `json:"hooks"`
	}
	if err := json.Unmarshal(jsonSnippet(snippet), &want); err != nil {
		return nil, nil, fmt.Errorf("internal: bad hook snippet: %w", err)
	}
	doc := map[string]any{}
	if len(strings.TrimSpace(string(existing))) > 0 {
		if err := json.Unmarshal(existing, &doc); err != nil {
			return nil, nil, fmt.Errorf("is not plain JSON (%v); edit it by hand with 'bctl hooks print'", err)
		}
	}
	hooks, _ := doc["hooks"].(map[string]any)
	if hooks == nil {
		if doc["hooks"] != nil {
			return nil, nil, fmt.Errorf("has a \"hooks\" entry that is not an object; edit it by hand")
		}
		hooks = map[string]any{}
	}
	var added []string
	events := make([]string, 0, len(want.Hooks))
	for ev := range want.Hooks {
		events = append(events, ev)
	}
	sort.Strings(events)
	for _, ev := range events {
		cur, _ := hooks[ev].([]any)
		if hooks[ev] != nil && cur == nil {
			return nil, nil, fmt.Errorf("hooks.%s is not a list; edit it by hand", ev)
		}
		if renameLegacyHookCommands(cur) {
			added = append(added, ev+" ("+legacyCLIName+" -> "+cliName+")")
			continue
		}
		raw, _ := json.Marshal(cur)
		if strings.Contains(string(raw), hookMarker) || strings.Contains(string(raw), resumeHookMarker) {
			continue
		}
		hooks[ev] = append(cur, want.Hooks[ev]...)
		added = append(added, ev)
	}
	doc["hooks"] = hooks
	out, err := json.MarshalIndent(doc, "", "  ")
	if err != nil {
		return nil, nil, err
	}
	return append(out, '\n'), added, nil
}

// renameLegacyHookCommands rewrites, in place, every hook command of one event that is the resume
// hook as an older release wrote it (naming beaglectl) to the same hook naming bctl. Only that exact
// command: a hook the user wrote around beaglectl is theirs. Reports whether it changed anything.
func renameLegacyHookCommands(groups []any) bool {
	changed := false
	for _, g := range groups {
		group, _ := g.(map[string]any)
		list, _ := group["hooks"].([]any)
		for _, h := range list {
			hook, _ := h.(map[string]any)
			if cmd, _ := hook["command"].(string); cmd == legacyResumeHookCommand {
				hook["command"] = resumeHookCommand
				changed = true
			}
		}
	}
	return changed
}

// mergeCodexHooks prepends Codex's `notify` line. TOML allows one `notify` key, so an existing one that
// is not ours is refused rather than replaced: the user's own notifier is theirs.
func mergeCodexHooks(existing, snippet string) (string, []string, error) {
	if strings.Contains(existing, hookMarker) {
		return existing, nil, nil
	}
	for _, l := range strings.Split(existing, "\n") {
		if strings.HasPrefix(strings.TrimSpace(l), "notify") {
			return "", nil, fmt.Errorf("already sets 'notify'; Codex allows one, so chain BeagleTerm's command from yours (see 'bctl hooks print codex')")
		}
	}
	var line string
	for _, l := range strings.Split(snippet, "\n") {
		if strings.HasPrefix(l, "notify") {
			line = l
		}
	}
	// Top-level keys must come before the first [table], so the line goes first.
	return line + "\n" + existing, []string{"notify"}, nil
}

func hookConfig(cli string) (string, bool) {
	switch cli {
	case "claude":
		return `# Claude Code — merge into ~/.claude/settings.json (or .claude/settings.json in a project).
# UserPromptSubmit -> working, Notification -> needs-input (with Claude's message), Stop -> idle,
# SessionStart -> how to resume this conversation (OSC 7577, 'bctl resume claude-hook'; needs
# bctl on PATH, does nothing outside a BeagleTerm terminal that offers resume).
# Writes to the controlling terminal (/dev/tty): macOS, Linux, WSL, SSH; with none (a headless
# session) it does nothing and still succeeds. For Claude on native Windows use the
# BeagleTerm agent plugin instead: its hooks run 'bctl activity hook <event>'.
{
  "hooks": {
    "UserPromptSubmit": [
      { "hooks": [ { "type": "command",
        "command": "{ printf '\\033]1337;BeagleState=working\\007' > /dev/tty; } 2>/dev/null || true" } ] }
    ],
    "Notification": [
      { "hooks": [ { "type": "command",
        "command": "msg=$(sed -n 's/.*\"message\" *: *\"\\([^\"]*\\)\".*/\\1/p' | head -c 160); { printf '\\033]1337;BeagleState=needs-input;%s\\007' \"${msg:-Claude needs your input}\" > /dev/tty; } 2>/dev/null || true" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command",
        "command": "{ printf '\\033]1337;BeagleState=idle\\007' > /dev/tty; } 2>/dev/null || true" } ] }
    ],
    "SessionStart": [
      { "hooks": [ { "type": "command",
        "command": "command -v bctl >/dev/null 2>&1 && bctl resume claude-hook; true", "timeout": 10 } ] }
    ]
  }
}
`, true
	case "codex":
		return `# Codex CLI — add to ~/.codex/config.toml.
# Codex runs this program with a JSON event as its last argument when a turn completes.
notify = ["sh", "-c", "{ printf '\\033]1337;BeagleState=idle\\007\\033]777;notify;Codex;Turn complete\\007' > /dev/tty; } 2>/dev/null || true"]
`, true
	case "gemini":
		return `# Gemini CLI — merge into ~/.gemini/settings.json.
# Hook event names have changed between Gemini CLI releases: check 'gemini --help' / its docs for the
# version you run, and keep the command, which is the part BeagleTerm cares about.
{
  "hooks": {
    "Notification": [
      { "hooks": [ { "type": "command",
        "command": "{ printf '\\033]1337;BeagleState=needs-input;Gemini needs your input\\007' > /dev/tty; } 2>/dev/null || true" } ] }
    ],
    "AfterAgent": [
      { "hooks": [ { "type": "command",
        "command": "{ printf '\\033]1337;BeagleState=idle\\007' > /dev/tty; } 2>/dev/null || true" } ] }
    ]
  }
}
`, true
	}
	return "", false
}
