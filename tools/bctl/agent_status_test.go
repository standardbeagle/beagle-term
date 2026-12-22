package main

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func statusOf(t *testing.T, a *agentSetup, agent string) agentState {
	t.Helper()
	for _, s := range a.status() {
		if s.Agent == agent {
			return s
		}
	}
	t.Fatalf("no status for %s", agent)
	return agentState{}
}

// What setup puts in, status sees and remove takes out, leaving the user's own settings as they were.
func TestAgentsStatusAndRemoveUndoSetup(t *testing.T) {
	for _, agent := range []string{"codex", "opencode", "gemini", "copilot"} {
		t.Run(agent, func(t *testing.T) {
			a, _, _ := newTestSetup(t, nil, false)
			file, _ := a.registration(agent)
			own := `{"theirs": {"keep": true}}`
			if agent == "codex" {
				own = "model = \"x\" # mine\n\n[mcp_servers.other]\ncommand = \"other\"\n"
			}
			if err := os.MkdirAll(filepath.Dir(file), 0o755); err != nil {
				t.Fatal(err)
			}
			if err := os.WriteFile(file, []byte(own), 0o600); err != nil {
				t.Fatal(err)
			}
			if statusOf(t, a, agent).SetUp {
				t.Fatal("set up before setup")
			}
			if err := a.setupAgents([]string{agent}, "user", a.defaultMarketplaceDir()); err != nil {
				t.Fatal(err)
			}
			if s := statusOf(t, a, agent); !s.SetUp || s.File != file {
				t.Fatalf("after setup: %+v", s)
			}
			if err := a.removeAgents([]string{agent}); err != nil {
				t.Fatal(err)
			}
			if statusOf(t, a, agent).SetUp {
				t.Fatal("still set up after remove")
			}
			got, _ := os.ReadFile(file)
			for _, keep := range map[bool][]string{true: {`model = "x" # mine`, "[mcp_servers.other]", `command = "other"`}, false: {`"keep": true`}}[agent == "codex"] {
				if !strings.Contains(string(got), keep) {
					t.Errorf("lost %q:\n%s", keep, got)
				}
			}
		})
	}
}

func TestDropCodexTableTakesItsSubTablesAndNothingElse(t *testing.T) {
	got, removed, err := dropCodexTable("a = 1\n[mcp_servers.beagleterm]\ncommand = \"bctl\"\nargs = [\"mcp\"]\n[mcp_servers.beagleterm.env]\nX = \"1\"\n[mcp_servers.beagleterm2]\ncommand = \"y\"\n")
	if err != nil || !removed || got != "a = 1\n[mcp_servers.beagleterm2]\ncommand = \"y\"\n" {
		t.Fatalf("%v %v %q", err, removed, got)
	}
	if same, removed, _ := dropCodexTable("a = 1 # [mcp_servers.beagleterm]\n"); removed || same != "a = 1 # [mcp_servers.beagleterm]\n" {
		t.Fatal("changed a file with nothing of ours")
	}
	for _, unsure := range []string{
		"note = \"\"\"\n[other]\n\"\"\"\n[mcp_servers.beagleterm]\ncommand = \"bctl\"\n",
		"[mcp_servers.beagleterm]\nargs = [\n[\"x\"],\n]\n",
	} {
		if _, _, err := dropCodexTable(unsure); err == nil {
			t.Errorf("guessed at:\n%s", unsure)
		}
	}
}

func TestAgentsRemoveKeepsLargeNumbersAndAnEditMadeMeanwhile(t *testing.T) {
	a, _, _ := newTestSetup(t, nil, false)
	file := geminiFile(a.home)
	_ = os.MkdirAll(filepath.Dir(file), 0o755)
	_ = os.WriteFile(file, []byte(`{"id": 12345678901234567890, "mcpServers": {"beagleterm": {"command": "bctl"}}}`), 0o600)
	if err := a.removeAgents([]string{"gemini"}); err != nil {
		t.Fatal(err)
	}
	if got, _ := os.ReadFile(file); !strings.Contains(string(got), "12345678901234567890") || strings.Contains(string(got), "beagleterm") {
		t.Fatalf("%s", got)
	}
	if err := a.writeWithBackup(file, []byte("what it was before"), []byte("{}")); err == nil {
		t.Fatal("wrote over an edit made since the file was read")
	}
}

func TestAgentsRemoveRefusesWhatItDoesNotKnowBeforeTouchingAnything(t *testing.T) {
	for _, args := range [][]string{{}, {"--agent", "codex", "--scope", "project"}, {"--agent", "codex,nope"}, {"codex"}, {"--agent", "codex", "--agent", "gemini"}} {
		if _, _, err := parseAgentsRemove(args); err == nil {
			t.Errorf("took %v", args)
		}
	}
	if agents, dry, err := parseAgentsRemove([]string{"--agent", "codex", "--dry-run"}); err != nil || !dry || len(agents) != 1 {
		t.Fatal(agents, dry, err)
	}
}

func TestAgentsStatusSaysWhenSettingsCannotBeChanged(t *testing.T) {
	a, _, _ := newTestSetup(t, nil, false)
	file := geminiFile(a.home)
	_ = os.MkdirAll(filepath.Dir(file), 0o755)
	_ = os.WriteFile(file, []byte("{ // comment\n}"), 0o600)
	if s := statusOf(t, a, "gemini"); s.Problem == "" || s.SetUp {
		t.Fatalf("%+v", s)
	}
}

// A settings file is read whole, so what is not one (a pipe, a directory, something huge) is refused, not waited for.
func TestReadSettingsRefusesWhatIsNotASettingsFile(t *testing.T) {
	dir := t.TempDir()
	if _, err := readSettings(dir); err == nil {
		t.Fatal("a directory was read")
	}
	big := filepath.Join(dir, "big.json")
	if err := os.WriteFile(big, make([]byte, maxSettingsBytes+1), 0o600); err != nil {
		t.Fatal(err)
	}
	if _, err := readSettings(big); err == nil {
		t.Fatal("an oversized file was read")
	}
	if _, err := readSettings(filepath.Join(dir, "none")); !os.IsNotExist(err) {
		t.Fatalf("a missing file: %v", err)
	}
}
