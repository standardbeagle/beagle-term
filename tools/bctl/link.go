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

// startedByEnv tells the child that an agent started it. An operation does not get its caller's environment, so a tool
// in it that treats an agent's work differently from the user's (fleet-run's by=agent label) could not know.
const startedByEnv = "BEAGLE_STARTED_BY"

// agentVars are the variables an agent's tool puts in the environment of what it runs.
var agentVars = []string{"CLAUDECODE", "CLAUDE_CODE_SESSION_ID", "AI_AGENT", "CODEX_THREAD_ID", "CODEX_SANDBOX", "CODEX_CI", "OPENCODE", "GEMINI_CLI", "ANTIGRAVITY_AGENT"}

// inAgent says whether an agent ran this command. One that was itself started by an agent's operation counts too.
func inAgent() bool {
	for _, v := range agentVars {
		if os.Getenv(v) != "" {
			return true
		}
	}
	return os.Getenv(startedByEnv) == "agent"
}

// byAgent adds the mark to a spawn's environment (which may be nil). Without it a child counts as the user's.
func byAgent(env map[string]string, agent bool) map[string]string {
	if !agent {
		return env
	}
	if env == nil {
		env = map[string]string{}
	}
	env[startedByEnv] = "agent"
	return env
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
// its parent whoever holds it (the parent's token made the link: process.input's IsRelated), so there
// is nothing to override here; a child the daemon cannot place is refused, and that refusal stands.
// It used to retry with the holder id the refusal printed - the one path in bctl that forced past
// an agent's hold unasked.
func tellParent(c *Client, parent, line string) error {
	_, err := sendInput(c, parent, line+"\r", "")
	return err
}
