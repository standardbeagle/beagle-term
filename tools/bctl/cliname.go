package main

import (
	"os"
	"path/filepath"
	"strings"
	"time"
)

// cliName is this tool's name: bctl (pronounced "beagle control", or "B control").
const cliName = "bctl"

// legacyCLIName is the name the tool had before it was bctl. A host may still carry a `beaglectl`
// compatibility shim (cmd/beaglectl) that runs bctl, and configs written by an older release name
// it: what bctl writes into another program's config, it recognises in this spelling too and
// rewrites to bctl rather than adding a second entry or reporting the user's file as different.
const legacyCLIName = "beaglectl"

// retireLegacySkill moves aside <skillsDir>/beaglectl/SKILL.md, the overview skill as an older release
// installed it (it is skills/bctl now), so an agent is not taught both names. Only a file that is that
// skill - its frontmatter says `name: beaglectl` - and only to a backup beside it, never deleted: a
// directory without a SKILL.md is no skill. Reports the move through say; a missing file is a no-op.
func retireLegacySkill(skillsDir string, dry bool, now time.Time, say func(format string, args ...any)) error {
	file := filepath.Join(skillsDir, legacyCLIName, "SKILL.md")
	data, err := os.ReadFile(file)
	if os.IsNotExist(err) {
		return nil
	}
	if err != nil {
		return err
	}
	if !isLegacySkill(data) {
		return nil
	}
	backup := file + ".beagle-bak-" + now.Format("20060102-150405")
	if dry {
		say("# dry run: would move the old %s skill %s to %s", legacyCLIName, file, backup)
		return nil
	}
	if err := os.Rename(file, backup); err != nil {
		return err
	}
	say("Moved the old %s skill aside (%s -> %s); it is the %s skill now.", legacyCLIName, file, backup, cliName)
	return nil
}

// isLegacySkill reports whether a SKILL.md's frontmatter names it `beaglectl`.
func isLegacySkill(data []byte) bool {
	text := strings.ReplaceAll(string(data), "\r\n", "\n")
	if !strings.HasPrefix(text, "---\n") {
		return false
	}
	end := strings.Index(text[4:], "\n---")
	if end < 0 {
		return false
	}
	for _, line := range strings.Split(text[4:4+end], "\n") {
		if strings.TrimSpace(line) == "name: "+legacyCLIName {
			return true
		}
	}
	return false
}
