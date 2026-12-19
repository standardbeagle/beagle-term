package main

import (
	"bytes"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

var t0 = time.Date(2026, 11, 7, 12, 0, 0, 0, time.UTC)

func TestInstallHooks_Claude_KeepsEverythingAndBacksUp(t *testing.T) {
	home := t.TempDir()
	p := filepath.Join(home, ".claude", "settings.json")
	os.MkdirAll(filepath.Dir(p), 0o755)
	orig := `{"theme":"dark","hooks":{"Stop":[{"hooks":[{"type":"command","command":"say done"}]}]}}`
	os.WriteFile(p, []byte(orig), 0o644)

	var out bytes.Buffer
	if err := installHooks("claude", home, false, false, t0, &out); err != nil {
		t.Fatal(err)
	}
	var doc map[string]any
	data, _ := os.ReadFile(p)
	if err := json.Unmarshal(data, &doc); err != nil {
		t.Fatalf("result is not JSON: %v\n%s", err, data)
	}
	if doc["theme"] != "dark" {
		t.Error("lost an unrelated setting")
	}
	stop := doc["hooks"].(map[string]any)["Stop"].([]any)
	if len(stop) != 2 || !strings.Contains(string(data), "say done") {
		t.Errorf("the user's own Stop hook must stay beside ours, got %d entries", len(stop))
	}
	for _, ev := range []string{"UserPromptSubmit", "Notification"} {
		if doc["hooks"].(map[string]any)[ev] == nil {
			t.Errorf("%s not added", ev)
		}
	}
	bak, _ := os.ReadFile(p + ".beagle-bak-20261107-120000")
	if string(bak) != orig {
		t.Errorf("backup is not the original: %q", bak)
	}
}

func TestInstallHooks_IsIdempotent(t *testing.T) {
	home := t.TempDir()
	var out bytes.Buffer
	if err := installHooks("claude", home, false, false, t0, &out); err != nil {
		t.Fatal(err)
	}
	p := filepath.Join(home, ".claude", "settings.json")
	first, _ := os.ReadFile(p)
	out.Reset()
	if err := installHooks("claude", home, false, false, t0.Add(time.Hour), &out); err != nil {
		t.Fatal(err)
	}
	second, _ := os.ReadFile(p)
	if !bytes.Equal(first, second) || !strings.Contains(out.String(), "Nothing to do") {
		t.Errorf("a second install must change nothing; out=%q", out.String())
	}
	matches, _ := filepath.Glob(p + ".beagle-bak-*")
	if len(matches) != 0 {
		t.Errorf("no existing file on the first run and no change on the second, so no backup; got %v", matches)
	}
}

func TestInstallHooks_DryRunWritesNothing(t *testing.T) {
	home := t.TempDir()
	var out bytes.Buffer
	if err := installHooks("gemini", home, false, true, t0, &out); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(filepath.Join(home, ".gemini")); !os.IsNotExist(err) {
		t.Error("dry run created files")
	}
	if !strings.Contains(out.String(), "dry run") || !strings.Contains(out.String(), "AfterAgent") {
		t.Errorf("dry run must show what it would write: %s", out.String())
	}
}

func TestInstallHooks_RefusesJSONItCannotParse(t *testing.T) {
	home := t.TempDir()
	p := filepath.Join(home, ".claude", "settings.json")
	os.MkdirAll(filepath.Dir(p), 0o755)
	os.WriteFile(p, []byte("{ // comments\n}"), 0o644)
	err := installHooks("claude", home, false, false, t0, &bytes.Buffer{})
	if err == nil || !strings.Contains(err.Error(), "not plain JSON") {
		t.Fatalf("want a refusal, got %v", err)
	}
	if b, _ := os.ReadFile(p); string(b) != "{ // comments\n}" {
		t.Error("an unparsable file must be left alone")
	}
}

func TestInstallHooks_Codex_PrependsAndRefusesAnExistingNotify(t *testing.T) {
	home := t.TempDir()
	p := filepath.Join(home, ".codex", "config.toml")
	os.MkdirAll(filepath.Dir(p), 0o755)
	os.WriteFile(p, []byte("model = \"x\"\n[tui]\na = 1\n"), 0o644)
	if err := installHooks("codex", home, false, false, t0, &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}
	b, _ := os.ReadFile(p)
	if !strings.HasPrefix(string(b), "notify = [") || !strings.Contains(string(b), "[tui]") {
		t.Errorf("notify must lead (top-level key) and the rest stay: %s", b)
	}

	home2 := t.TempDir()
	p2 := filepath.Join(home2, ".codex", "config.toml")
	os.MkdirAll(filepath.Dir(p2), 0o755)
	os.WriteFile(p2, []byte("notify = [\"my-notifier\"]\n"), 0o644)
	err := installHooks("codex", home2, false, false, t0, &bytes.Buffer{})
	if err == nil || !strings.Contains(err.Error(), "already sets 'notify'") {
		t.Fatalf("want a refusal, got %v", err)
	}
}

func TestInstallHooks_CodexHasNoProjectFile(t *testing.T) {
	if err := installHooks("codex", t.TempDir(), true, false, t0, &bytes.Buffer{}); err == nil {
		t.Fatal("want an error")
	}
}
