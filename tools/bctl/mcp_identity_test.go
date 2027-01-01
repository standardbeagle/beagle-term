package main

import (
	"os"
	"testing"
)

func TestAPlaceholderIsNoIdentity(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "${env:BEAGLE_PROCESS_ID}")
	t.Setenv("BEAGLE_PROCESS_TOKEN", "")
	t.Setenv("BEAGLE_DAEMON_SOCKET", "/run/x.sock")
	dropUnfilledVars()
	if _, set := os.LookupEnv("BEAGLE_PROCESS_ID"); set {
		t.Error("a placeholder was kept as an id")
	}
	if _, set := os.LookupEnv("BEAGLE_PROCESS_TOKEN"); set {
		t.Error("an empty token was kept")
	}
	if os.Getenv("BEAGLE_DAEMON_SOCKET") != "/run/x.sock" {
		t.Error("a real value was dropped")
	}
}

// Codex runs a tool without asking only when it says it destroys nothing and reaches nobody else.
func TestToolsThatOnlySpeakToTheUserSaySo(t *testing.T) {
	tools := map[string]mcpTool{}
	for _, tool := range mcpTools() {
		tools[tool.Name] = tool
	}
	for _, name := range []string{"notice_post", "interview_ask", "interview_done", "surface_post", "surface_ask", "surface_update", "note_pin", "status_set", "status_clear"} {
		if a := tools[name].Annotations; a["destructiveHint"] != false || a["openWorldHint"] != false || a["readOnlyHint"] != false {
			t.Errorf("%s: %v", name, a)
		}
	}
	for _, name := range []string{"terminal_send", "run_command", "ui"} {
		if _, said := tools[name].Annotations["destructiveHint"]; said && tools[name].Annotations["destructiveHint"] == false {
			t.Errorf("%s does more than speak to the user", name)
		}
	}
}
