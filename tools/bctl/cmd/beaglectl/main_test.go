package main

import (
	"os"
	"path/filepath"
	"testing"
	"time"
)

func TestTheMCPServerNeverGetsTheNotice(t *testing.T) {
	if wantsNotice([]string{"mcp"}) {
		t.Fatal("beaglectl mcp must not write the notice: its streams are the MCP client's")
	}
	if !wantsNotice([]string{"msg", "recv"}) || !wantsNotice(nil) {
		t.Fatal("other calls may get the notice")
	}
}

func TestTheNoticeIsShownAtMostOnceADay(t *testing.T) {
	stamp := filepath.Join(t.TempDir(), "bctl", "beaglectl-notice")
	now := time.Date(2026, 12, 19, 10, 0, 0, 0, time.UTC)
	if !noticeDue(stamp, now) {
		t.Fatal("the first call is due")
	}
	if noticeDue(stamp, now.Add(time.Hour)) {
		t.Fatal("a second call within the day must stay quiet")
	}
	if !noticeDue(stamp, now.Add(noticeEvery+time.Minute)) {
		t.Fatal("a call a day later is due again")
	}
}

func TestNoStampFileMeansNoNotice(t *testing.T) {
	if noticeDue("", time.Now()) {
		t.Fatal("without a cache directory the shim stays quiet rather than print every time")
	}
	blocked := filepath.Join(t.TempDir(), "file")
	if err := os.WriteFile(blocked, nil, 0o600); err != nil {
		t.Fatal(err)
	}
	if noticeDue(filepath.Join(blocked, "sub", "stamp"), time.Now()) {
		t.Fatal("an unwritable stamp must not print every time")
	}
}

func TestFindsTheBctlBesideIt(t *testing.T) {
	// The test binary's own directory holds no bctl, so it falls back to PATH; put one there.
	dir := t.TempDir()
	name := newName
	if os.PathSeparator == '\\' {
		name += ".exe"
	}
	if err := os.WriteFile(filepath.Join(dir, name), []byte("#!/bin/sh\n"), 0o755); err != nil {
		t.Fatal(err)
	}
	t.Setenv("PATH", dir)
	got, err := findBctl()
	if err != nil {
		t.Fatal(err)
	}
	if filepath.Dir(got) != dir {
		t.Fatalf("found %s, want the one in %s", got, dir)
	}
}
