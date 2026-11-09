package main

import (
	"bytes"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

var skillNow = time.Date(2026, 11, 9, 7, 0, 0, 0, time.UTC)

func TestInstallSkillWritesTheFileUnderTheBase(t *testing.T) {
	base := t.TempDir()
	var out bytes.Buffer
	if err := installSkill(base, false, skillNow, &out); err != nil {
		t.Fatal(err)
	}
	got, err := os.ReadFile(filepath.Join(base, ".claude", "skills", "beaglectl", "SKILL.md"))
	if err != nil {
		t.Fatal(err)
	}
	if string(got) != skillText {
		t.Fatal("installed skill differs from the built-in text")
	}
}

func TestInstallSkillDryRunWritesNothing(t *testing.T) {
	base := t.TempDir()
	var out bytes.Buffer
	if err := installSkill(base, true, skillNow, &out); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(filepath.Join(base, ".claude")); !os.IsNotExist(err) {
		t.Fatalf("dry run created files: %v", err)
	}
	if !strings.Contains(out.String(), "dry run") {
		t.Fatalf("dry run did not say so: %q", out.String())
	}
}

func TestInstallSkillBacksUpADifferentFileAndLeavesAnIdenticalOneAlone(t *testing.T) {
	base := t.TempDir()
	dir := filepath.Join(base, ".claude", "skills", "beaglectl")
	if err := os.MkdirAll(dir, 0o755); err != nil {
		t.Fatal(err)
	}
	path := filepath.Join(dir, "SKILL.md")
	if err := os.WriteFile(path, []byte("my own notes"), 0o644); err != nil {
		t.Fatal(err)
	}
	var out bytes.Buffer
	if err := installSkill(base, false, skillNow, &out); err != nil {
		t.Fatal(err)
	}
	backup, err := os.ReadFile(path + ".beagle-bak-20261109-070000")
	if err != nil || string(backup) != "my own notes" {
		t.Fatalf("previous file was not saved: %v %q", err, backup)
	}

	out.Reset()
	if err := installSkill(base, false, skillNow.Add(time.Hour), &out); err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(out.String(), "Nothing to do") {
		t.Fatalf("a second install should be a no-op: %q", out.String())
	}
	if entries, _ := os.ReadDir(dir); len(entries) != 2 {
		t.Fatalf("a no-op install must not add a backup, found %d files", len(entries))
	}
}

// The skill is the instructions an agent follows, so every verb it teaches must be one the CLI has.
func TestSkillMentionsOnlyVerbsTheUsageText(t *testing.T) {
	for _, verb := range []string{"term list", "term read", "term send", "term key", "term wait", "term kill", "term rename", "term split", "op start", "op wait", "activity report", "hooks install"} {
		if !strings.Contains(skillText, "beaglectl "+verb) {
			t.Errorf("skill does not teach %q", verb)
		}
	}
	if !strings.HasPrefix(skillText, "---\nname: beaglectl\n") {
		t.Fatal("skill front matter is missing its name")
	}
}
