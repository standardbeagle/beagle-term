package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func guardTool(t *testing.T, dir, name string) string {
	t.Helper()
	p := filepath.Join(dir, name)
	if err := os.WriteFile(p, []byte("#!/bin/sh\n"), 0o755); err != nil {
		t.Fatal(err)
	}
	return p
}

func TestGuardFindsTheRealToolPastTheShims(t *testing.T) {
	shims, bin := t.TempDir(), t.TempDir()
	guardTool(t, shims, "go")
	real := guardTool(t, bin, "go")
	path := shims + string(os.PathListSeparator) + bin
	if got := guardFindReal("go", path, shims); got != real {
		t.Fatalf("got %q, want %q", got, real)
	}
	if got := guardFindReal("go", shims, shims); got != "" {
		t.Fatalf("only the shim on PATH: got %q, want nothing", got)
	}
}

type guardCall struct {
	argv     []string
	ran      bool
	failOpen error
}

func guardHarness(t *testing.T, answer *guardAnswer, askErr error) (int, *guardCall, map[string]any, string) {
	t.Helper()
	shims, bin := t.TempDir(), t.TempDir()
	guardTool(t, shims, "go")
	real := guardTool(t, bin, "go")
	tman := guardTool(t, bin, "tman")
	env := map[string]string{"PATH": shims + string(os.PathListSeparator) + bin, guardDirEnv: shims}
	var asked map[string]any
	call := &guardCall{}
	var stderr bytes.Buffer
	code := guardRun("go", []string{"test", "./..."}, func(k string) string { return env[k] },
		func(p map[string]any) (*guardAnswer, error) { asked = p; return answer, askErr },
		func(argv []string, _ []string) error { call.argv, call.ran = argv, true; return nil },
		func(_ string, err error) { call.failOpen = err }, &stderr)
	if asked != nil && (asked["real"] != real || asked["tman"] != tman || asked["tool"] != "go") {
		t.Fatalf("asked %v: want the real go %q and tman %q", asked, real, tman)
	}
	return code, call, asked, stderr.String()
}

func TestGuardExecsWhatTheDaemonAnswers(t *testing.T) {
	code, call, _, _ := guardHarness(t, &guardAnswer{Action: "capped", Exec: []string{"/t/tman", "run", "--queue", "hub-steps", "--", "/b/go", "test"}}, nil)
	if code != 0 || !call.ran || strings.Join(call.argv, " ") != "/t/tman run --queue hub-steps -- /b/go test" {
		t.Fatalf("code %d, ran %v %v", code, call.ran, call.argv)
	}
}

func TestGuardPrintsARefusalAndRunsNothing(t *testing.T) {
	exit := 126
	code, call, _, stderr := guardHarness(t, &guardAnswer{Action: "refuse", Message: "run it elsewhere: build-elsewhere 'go test ./...'", ExitCode: &exit}, nil)
	if code != 126 || call.ran || !strings.Contains(stderr, "build-elsewhere 'go test ./...'") {
		t.Fatalf("code %d, ran %v, stderr %q", code, call.ran, stderr)
	}
}

func TestGuardRunsTheToolWhenNoDaemonAnswers(t *testing.T) {
	code, call, asked, _ := guardHarness(t, nil, errors.New("no daemon"))
	if code != 0 || !call.ran || len(call.argv) != 3 || filepath.Base(call.argv[0]) != "go" || call.argv[1] != "test" {
		t.Fatalf("code %d, ran %v %v", code, call.ran, call.argv)
	}
	if asked == nil {
		t.Fatal("the daemon was never asked")
	}
	if call.failOpen == nil || call.failOpen.Error() != "no daemon" {
		t.Fatalf("a step run without the daemon's answer must be logged; logged %v", call.failOpen)
	}
}

func TestGuardLogsNothingWhenTheDaemonAnswers(t *testing.T) {
	_, call, _, _ := guardHarness(t, &guardAnswer{Action: "run", Exec: []string{"/b/go", "test"}}, nil)
	if call.failOpen != nil {
		t.Fatalf("answered, yet logged %v", call.failOpen)
	}
}

func TestGuardFailOpenLogIsOneJSONLineAndBounded(t *testing.T) {
	dir := t.TempDir()
	at := time.Date(2026, 12, 21, 6, 0, 0, 0, time.UTC)
	if err := guardLogFailOpen(dir, "go", []string{"test", "./..."}, errors.New("the session server did not answer"), at, 1<<20); err != nil {
		t.Fatal(err)
	}
	raw, err := os.ReadFile(filepath.Join(dir, guardFailOpenLog))
	if err != nil {
		t.Fatal(err)
	}
	var line map[string]any
	if err := json.Unmarshal(bytes.TrimSpace(raw), &line); err != nil || bytes.Count(raw, []byte("\n")) != 1 {
		t.Fatalf("want one JSON line, got %q (%v)", raw, err)
	}
	if line["tool"] != "go" || line["step"] != "test" || line["error"] != "the session server did not answer" || line["at"] != "2026-12-21T06:00:00Z" {
		t.Fatalf("line %v", line)
	}
	// past the bound the file is moved aside whole (one older generation), never truncated in place
	for i := 0; i < 50; i++ {
		if err := guardLogFailOpen(dir, "go", []string{"test"}, errors.New("x"), at, 512); err != nil {
			t.Fatal(err)
		}
	}
	fi, err := os.Stat(filepath.Join(dir, guardFailOpenLog))
	if err != nil || fi.Size() > 512+256 {
		t.Fatalf("live log %v bytes (%v): want it bounded", fi.Size(), err)
	}
	if _, err := os.Stat(filepath.Join(dir, guardFailOpenLog+".1")); err != nil {
		t.Fatalf("the older generation is kept: %v", err)
	}
}
