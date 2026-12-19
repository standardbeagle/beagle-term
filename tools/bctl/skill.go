package main

import (
	_ "embed"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"time"
)

// cmdSkill implements `bctl skill print|install`.
//
// The skill is a Claude Code SKILL.md that tells an agent what bctl can do and the order to use
// the verbs in. install writes it to ~/.claude/skills/bctl/SKILL.md (or ./.claude/skills/… with
// --project). Like `hooks install` it saves the previous file first and supports --dry-run.
func cmdSkill(args []string) {
	const usage = "Usage: bctl skill print\n       bctl skill install [--dry-run] [--project]"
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

// installSkill writes the skill under base/.claude/skills/bctl. `now` stamps the backup name.
func installSkill(base string, dry bool, now time.Time, out io.Writer) error {
	path := filepath.Join(base, ".claude", "skills", "bctl", "SKILL.md")
	existing, err := os.ReadFile(path)
	if err != nil && !os.IsNotExist(err) {
		return err
	}
	sayTo := func(format string, args ...any) { fmt.Fprintf(out, format+"\n", args...) }
	if err := retireLegacySkill(filepath.Join(base, ".claude", "skills"), dry, now, sayTo); err != nil {
		return err
	}
	if string(existing) == skillText {
		fmt.Fprintf(out, "The bctl skill is already installed (%s). Nothing to do.\n", path)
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
	fmt.Fprintf(out, "Installed the bctl skill at %s\n", path)
	return nil
}

// skillText is the overview skill. It is the plugin's skills/bctl/SKILL.md, embedded, so
// `skill print|install`, `plugin install` and `agents setup` hand out one text (agent_plugin.go).
// Edit that file, not a string here.
//
//go:embed agent-plugin/beagleterm/skills/bctl/SKILL.md
var skillText string
