package main

import (
	"encoding/json"
	"strings"
	"testing"
)

// The plugin's hooks are how every Claude terminal on every host reports to BeagleTerm with no setup: the daemon
// names the bundled plugin in each terminal's CLAUDE_CODE_PLUGIN_DIRS (AgentPluginEnvironment), so its
// hooks/hooks.json is what runs. These hold that file to the CLI: every command is a `bctl` verb that exists,
// installed under the Claude Code event it was written for, and the activity and turn hooks the dock and the
// project view read are all there.

type pluginHooksDoc struct {
	Hooks map[string][]struct {
		Matcher string `json:"matcher"`
		Hooks   []struct {
			Type    string `json:"type"`
			Command string `json:"command"`
			Timeout int    `json:"timeout"`
		} `json:"hooks"`
	} `json:"hooks"`
}

func pluginHookCommands(t *testing.T) map[string][]string {
	t.Helper()
	var doc pluginHooksDoc
	if err := json.Unmarshal(embedded(t, "beagleterm/hooks/hooks.json"), &doc); err != nil {
		t.Fatalf("hooks/hooks.json: %v", err)
	}
	out := map[string][]string{}
	for event, groups := range doc.Hooks {
		for _, g := range groups {
			for _, h := range g.Hooks {
				if h.Type != "command" {
					t.Errorf("%s: hook type %q, want command", event, h.Type)
				}
				if h.Timeout <= 0 {
					t.Errorf("%s: %q has no timeout; a hook must never hold the agent's turn unbounded", event, h.Command)
				}
				out[event] = append(out[event], h.Command)
			}
		}
	}
	return out
}

func TestPluginHooksAreBctlVerbsUnderTheirOwnEvent(t *testing.T) {
	byVerb := map[string]map[string]string{
		"activity": hookEvents,
		"msg":      msgHookEvents,
		"turn": {
			"user-prompt-submit": "UserPromptSubmit",
			"post-tool-use":      "PostToolUse",
			"stop":               "Stop",
		},
		"fleet": {"pre-agent": "PreToolUse", "subagent-stop": "SubagentStop"},
	}
	for event, commands := range pluginHookCommands(t) {
		for _, c := range commands {
			f := strings.Fields(c)
			if len(f) < 2 || f[0] != "bctl" {
				t.Errorf("%s: %q is not a bctl command", event, c)
				continue
			}
			if f[1] == "resume" {
				if c != "bctl resume claude-hook" || event != "SessionStart" {
					t.Errorf("%s: unexpected resume hook %q", event, c)
				}
				continue
			}
			events, ok := byVerb[f[1]]
			if !ok || len(f) != 4 || f[2] != "hook" {
				t.Errorf("%s: %q is not `bctl <verb> hook <event>` for a verb with hooks", event, c)
				continue
			}
			if want, ok := events[f[3]]; !ok || want != event {
				t.Errorf("%q is installed under %s; the CLI writes it for %q", c, event, want)
			}
		}
	}
	// turnHookEvents is the CLI's own table: the test's copy above must not outgrow it.
	for e := range byVerb["turn"] {
		if _, ok := turnHookEvents[e]; !ok {
			t.Errorf("turn hook %q is not one bctl turn hook knows", e)
		}
	}
}

func TestPluginCarriesTheTurnAndActivityHooksOnEveryEventTheyNeed(t *testing.T) {
	got := pluginHookCommands(t)
	want := map[string][]string{
		"UserPromptSubmit": {"bctl activity hook user-prompt-submit", "bctl turn hook user-prompt-submit"},
		"PostToolUse":      {"bctl activity hook post-tool-use", "bctl turn hook post-tool-use"},
		"Stop":             {"bctl activity hook stop", "bctl turn hook stop"},
		"SessionStart":     {"bctl activity hook session-start"},
		"PreToolUse":       {"bctl activity hook pre-tool-use"},
		"Notification":     {"bctl activity hook notification"},
		"SubagentStop":     {"bctl activity hook subagent-stop"},
		// What tells the daemon a tool or subagent is running, the turn was interrupted, or the agent is gone: without
		// them a Bash call that fails, an Esc and a quit read as a tool still running, a turn still open, an agent
		// still working (AgentWork.cs, ActivityQuiet.cs).
		"PostToolUseFailure": {"bctl activity hook post-tool-use-failure"},
		"SubagentStart":      {"bctl activity hook subagent-start"},
		"SessionEnd":         {"bctl activity hook session-end"},
		"Interrupt":          {"bctl activity hook interrupt"},
		"StopFailure":        {"bctl activity hook stop-failure"},
		// A step that was refused may still be to do (Backlog/BacklogClosingWord.cs).
		"PermissionDenied":  {"bctl activity hook permission-denied"},
		"PermissionRequest": {"bctl activity hook permission-request"},
	}
	for event, commands := range want {
		for _, c := range commands {
			found := false
			for _, g := range got[event] {
				found = found || g == c
			}
			if !found {
				t.Errorf("%s is missing %q: Claude terminals would not report it", event, c)
			}
		}
	}
}
