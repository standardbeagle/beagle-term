package main

import (
	"bytes"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// Configs an older release wrote name beaglectl. What bctl itself wrote there is rewritten to bctl;
// what the user wrote is left alone.

func TestSetupRewritesTheEntriesAnOlderReleaseWroteAndLeavesTheUsersOwn(t *testing.T) {
	cp := t.TempDir()
	a, _, out := newTestSetup(t, map[string]string{"COPILOT_HOME": cp}, false)

	gemini := filepath.Join(a.home, ".gemini", "settings.json")
	_ = os.MkdirAll(filepath.Dir(gemini), 0o755)
	_ = os.WriteFile(gemini, []byte(`{"theme":"x","mcpServers":{"beagleterm":{"command":"beaglectl","args":["mcp"]}}}`), 0o644)
	if err := a.setupGemini("user"); err != nil {
		t.Fatal(err)
	}
	var doc map[string]any
	raw, _ := os.ReadFile(gemini)
	_ = json.Unmarshal(raw, &doc)
	entry := doc["mcpServers"].(map[string]any)["beagleterm"].(map[string]any)
	if entry["command"] != "bctl" || doc["theme"] != "x" {
		t.Fatalf("gemini's old beaglectl entry was not rewritten to bctl (or lost a setting): %s", raw)
	}
	if !strings.Contains(out.String(), "beaglectl -> bctl") {
		t.Fatalf("the rewrite must be reported: %s", out)
	}
	if _, err := os.Stat(gemini + ".beagle-bak-20261122-090000"); err != nil {
		t.Fatal("the rewritten file was not backed up first")
	}

	copilot := filepath.Join(cp, "mcp-config.json")
	_ = os.WriteFile(copilot, []byte(`{"mcpServers":{"beagleterm":{"type":"local","command":"beaglectl","args":["mcp"],"tools":["*"]}}}`), 0o644)
	if err := a.setupCopilot("user"); err != nil {
		t.Fatal(err)
	}
	if b, _ := os.ReadFile(copilot); !strings.Contains(string(b), `"command": "bctl"`) || strings.Contains(string(b), "beaglectl") {
		t.Fatalf("copilot's old entry was not rewritten: %s", b)
	}

	opencode := filepath.Join(a.cwd, "opencode.json")
	_ = os.WriteFile(opencode, []byte(`{"mcp":{"beagleterm":{"type":"local","command":["beaglectl","mcp"],"enabled":true}}}`), 0o644)
	if err := a.setupOpencode("project"); err != nil {
		t.Fatal(err)
	}
	if b, _ := os.ReadFile(opencode); strings.Contains(string(b), "beaglectl") || !strings.Contains(string(b), `"bctl"`) {
		t.Fatalf("opencode's old entry was not rewritten: %s", b)
	}

	// A beaglectl entry the user changed (another path, another argument) is theirs.
	_ = os.WriteFile(gemini, []byte(`{"mcpServers":{"beagleterm":{"command":"beaglectl","args":["mcp","--verbose"]}}}`), 0o644)
	out.Reset()
	if err := a.setupGemini("user"); err != nil {
		t.Fatal(err)
	}
	if b, _ := os.ReadFile(gemini); !strings.Contains(string(b), "--verbose") || !strings.Contains(out.String(), "differently") {
		t.Fatalf("a user's own beaglectl entry was replaced: %s / %s", b, out)
	}
}

func TestCodexRenamesOnlyTheOldCommandInItsOwnTable(t *testing.T) {
	codexHome := t.TempDir()
	a, _, out := newTestSetup(t, map[string]string{"CODEX_HOME": codexHome}, false)
	file := filepath.Join(codexHome, "config.toml")
	orig := "model = \"o5\"\n\n[mcp_servers.other]\ncommand = \"beaglectl\"\n\n[mcp_servers.beagleterm]\ncommand = \"beaglectl\"\nargs = [\"mcp\"]\n"
	_ = os.WriteFile(file, []byte(orig), 0o644)
	if err := a.setupCodex("user"); err != nil {
		t.Fatal(err)
	}
	got, _ := os.ReadFile(file)
	want := "model = \"o5\"\n\n[mcp_servers.other]\ncommand = \"beaglectl\"\n\n[mcp_servers.beagleterm]\ncommand = \"bctl\"\nargs = [\"mcp\"]\n" + codexVars() + "\n"
	if string(got) != want {
		t.Fatalf("config.toml =\n%s\nwant\n%s", got, want)
	}
	if !strings.Contains(out.String(), "now runs bctl") {
		t.Fatalf("the rename must be reported: %s", out)
	}
	if err := a.setupCodex("user"); err != nil {
		t.Fatal(err)
	}
	if again, _ := os.ReadFile(file); !bytes.Equal(again, got) {
		t.Fatal("a second run changed config.toml")
	}

	// A command the user changed is theirs.
	mine := "[mcp_servers.beagleterm]\ncommand = \"/opt/beaglectl-wrapper\"\n"
	_ = os.WriteFile(file, []byte(mine), 0o644)
	if err := a.setupCodex("user"); err != nil {
		t.Fatal(err)
	}
	if b, _ := os.ReadFile(file); string(b) != mine {
		t.Fatalf("a user's own command was changed: %s", b)
	}
}

func TestInstallHooksRewritesTheOldResumeHookAndKeepsTheRest(t *testing.T) {
	home := t.TempDir()
	p := filepath.Join(home, ".claude", "settings.json")
	_ = os.MkdirAll(filepath.Dir(p), 0o755)
	old := map[string]any{"hooks": map[string]any{
		"SessionStart": []any{map[string]any{"hooks": []any{
			map[string]any{"type": "command", "command": legacyResumeHookCommand, "timeout": 10},
			map[string]any{"type": "command", "command": "beaglectl msg hook session-start --mine"},
		}}},
		"UserPromptSubmit": []any{map[string]any{"hooks": []any{map[string]any{"type": "command", "command": "printf BeagleState"}}}},
		"Notification":     []any{map[string]any{"hooks": []any{map[string]any{"type": "command", "command": "printf BeagleState"}}}},
		"Stop":             []any{map[string]any{"hooks": []any{map[string]any{"type": "command", "command": "printf BeagleState"}}}},
	}}
	raw, _ := json.Marshal(old)
	_ = os.WriteFile(p, raw, 0o644)
	var out bytes.Buffer
	if err := installHooks("claude", home, false, false, t0, &out); err != nil {
		t.Fatal(err)
	}
	data, _ := os.ReadFile(p)
	// Compared as text after a round trip: json.MarshalIndent escapes the command's > and &.
	var back map[string]any
	_ = json.Unmarshal(data, &back)
	text, _ := json.Marshal(back)
	if strings.Contains(string(data), "beaglectl resume") || !strings.Contains(string(text), "bctl resume claude-hook") {
		t.Fatalf("the old resume hook was not rewritten to bctl:\n%s", data)
	}
	if !strings.Contains(string(data), "beaglectl msg hook session-start --mine") {
		t.Fatalf("a hook the user wrote around beaglectl must stay as it is:\n%s", data)
	}
	if strings.Count(string(data), "resume claude-hook") != 1 {
		t.Fatalf("the resume hook must not be added a second time:\n%s", data)
	}
	snippet, _ := hookConfig("claude")
	if !strings.Contains(snippet, resumeHookCommand) {
		t.Fatal("the printed snippet must carry resumeHookCommand, which the rewrite installs")
	}
}

func TestRetireLegacySkillMovesOnlyTheOldOverviewSkill(t *testing.T) {
	dir := t.TempDir()
	ours := filepath.Join(dir, "beaglectl", "SKILL.md")
	_ = os.MkdirAll(filepath.Dir(ours), 0o755)
	_ = os.WriteFile(ours, []byte("---\nname: beaglectl\ndescription: x\n---\nbody\n"), 0o644)
	var said []string
	say := func(f string, a ...any) { said = append(said, f) }
	if err := retireLegacySkill(dir, true, t0, say); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(ours); err != nil {
		t.Fatal("a dry run moved the skill")
	}
	if err := retireLegacySkill(dir, false, t0, say); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(ours); !os.IsNotExist(err) {
		t.Fatal("the old skill is still where an agent loads it")
	}
	if _, err := os.Stat(ours + ".beagle-bak-20261107-120000"); err != nil {
		t.Fatal("the old skill was not kept as a backup")
	}

	// A skill of the user's own that happens to live there is not ours to move.
	_ = os.WriteFile(ours, []byte("---\nname: my-beaglectl-notes\n---\n"), 0o644)
	if err := retireLegacySkill(dir, false, t0, say); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(ours); err != nil {
		t.Fatal("a skill that is not the old overview skill was moved")
	}
	if err := retireLegacySkill(t.TempDir(), false, t0, say); err != nil {
		t.Fatalf("no old skill is a no-op: %v", err)
	}
}

func TestInstallSkillRetiresTheOldOne(t *testing.T) {
	base := t.TempDir()
	old := filepath.Join(base, ".claude", "skills", "beaglectl", "SKILL.md")
	_ = os.MkdirAll(filepath.Dir(old), 0o755)
	_ = os.WriteFile(old, []byte("---\nname: beaglectl\n---\n"), 0o644)
	var out bytes.Buffer
	if err := installSkill(base, false, t0, &out); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(old); !os.IsNotExist(err) {
		t.Fatal("installing bctl left the old beaglectl skill in place")
	}
	if _, err := os.Stat(filepath.Join(base, ".claude", "skills", "bctl", "SKILL.md")); err != nil {
		t.Fatal("bctl skill not installed")
	}
}

func TestItemsQueuedUnderTheOldNameAreStillLocal(t *testing.T) {
	for _, kind := range []string{"bctl", "beaglectl"} {
		var it backlogItem
		if err := json.Unmarshal([]byte(`{"source":{"kind":"`+kind+`"}}`), &it); err != nil {
			t.Fatal(err)
		}
		if got := it.importedFrom(); got != "" {
			t.Errorf("an item queued with %s reads as imported from %q", kind, got)
		}
	}
}

func TestEditorShimIsRecognisedUnderEitherName(t *testing.T) {
	for _, editor := range []string{"bctl edit", "/opt/x/beaglectl edit --wait", `C:\b\bctl.exe edit`, "program-edit"} {
		if !namesEditShim(editor) {
			t.Errorf("%q is BeagleTerm's editor shim", editor)
		}
	}
	if namesEditShim("bctl") || namesEditShim("vim") {
		t.Error("only `<tool> edit` is the shim")
	}
}
