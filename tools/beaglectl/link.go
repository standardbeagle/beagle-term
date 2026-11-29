package main

import (
	"os"
	"strings"
)

// reportToEnv names the parent terminal a child was started to report to (`op start --report-to`).
const reportToEnv = "BEAGLE_REPORT_TO"

// maxLinkLine caps what a child can type into its parent, so a runaway evidence string is not pasted whole.
const maxLinkLine = 200

// reportEnv is the environment a linked child is spawned with. "self" means the terminal running this
// command. An empty or unresolvable parent links nothing.
func reportEnv(reportTo string) map[string]string {
	if reportTo == "self" {
		reportTo = os.Getenv("BEAGLE_PROCESS_ID")
	}
	if reportTo == "" {
		return nil
	}
	return map[string]string{reportToEnv: reportTo}
}

// linkLine is the one line a linked child types into its parent for a state worth interrupting for:
// needs-input and idle. Anything else is not said. Control characters are removed (the text may come
// from a terminal's screen) and the line is capped, with a prefix that marks it as machine-sent.
func linkLine(state, evidence, child string) string {
	var what string
	switch state {
	case "needs-input":
		what = "needs input"
	case "idle":
		what = "is idle"
	default:
		return ""
	}
	// The leading "# " makes the line a comment to a shell (bash, zsh, PowerShell), because the
	// parent may be a shell prompt and the evidence is child-controlled: without it `;`, `$(...)`
	// or backticks in the evidence would be executed by the parent.
	line := "# [beagleterm child " + shortID(child) + " " + what + "]"
	if ev := cleanLine(evidence); ev != "" {
		line += " " + ev
	}
	return truncateRunes(line, maxLinkLine)
}

func shortID(id string) string {
	if len(id) > 8 {
		return id[:8]
	}
	return id
}

// cleanLine drops control characters (newlines, escapes, tabs become single spaces) and trims.
func cleanLine(s string) string {
	var b strings.Builder
	for _, r := range s {
		if r < 0x20 || r == 0x7f || (r >= 0x80 && r < 0xa0) {
			b.WriteRune(' ')
			continue
		}
		b.WriteRune(r)
	}
	return strings.Join(strings.Fields(b.String()), " ")
}

func truncateRunes(s string, n int) string {
	r := []rune(s)
	if len(r) <= n {
		return s
	}
	return string(r[:n])
}

// tellParent types line plus Enter into the parent. The daemon lets a proven report-to child type into
// its parent even while the user's window holds it (the parent's token made the link). An agent's
// client holding the parent may still refuse; the child is linked on purpose, so it names that holder
// and retries once. This is the only override path: nothing else in beaglectl forces past the guard
// unasked, and it never forces past the user's window (no holder id is ever given for one).
func tellParent(c *Client, parent, line string) error {
	_, err := sendInput(c, parent, line+"\r", "")
	if err == nil {
		return nil
	}
	if holder := holderOf(err); holder != "" {
		_, err = sendInput(c, parent, line+"\r", holder)
	}
	return err
}
