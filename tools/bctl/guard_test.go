package main

import (
	"bytes"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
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
	argv []string
	ran  bool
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
		func(argv []string, _ []string) error { call.argv, call.ran = argv, true; return nil }, &stderr)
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
	code, call, _, stderr := guardHarness(t, &guardAnswer{Action: "refuse", Message: "run it on a runner: fleet-run --dirty -- 'go test ./...'", ExitCode: &exit}, nil)
	if code != 126 || call.ran || !strings.Contains(stderr, "fleet-run --dirty -- 'go test ./...'") {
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
}
