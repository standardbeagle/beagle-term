package main

import (
	"bytes"
	"strings"
	"testing"
)

// A hook's stdin over the read limit was cut short silently, then reported as "not JSON" or read as an empty
// payload. It is now refused as too large, by name.
func TestHookInput_OverTheLimit_IsTooLarge_NotTruncated(t *testing.T) {
	if _, err := readHookInput(strings.NewReader(strings.Repeat("x", 11)), 10); err == nil || !strings.Contains(err.Error(), "over 10 bytes") {
		t.Fatalf("err = %v, want a too-large error naming the limit", err)
	}
	got, err := readHookInput(strings.NewReader(`{"a":1}`), 10)
	if err != nil || string(got) != `{"a":1}` {
		t.Fatalf("got %q, %v", got, err)
	}
}

// A turn hook given too much input says so on stderr (the hook still exits 0: an agent's hook must never fail it).
func TestTurnHook_OversizedInput_SaysSo(t *testing.T) {
	old := hookInputLimit
	hookInputLimit = 16
	defer func() { hookInputLimit = old }()
	var errOut bytes.Buffer
	getenv := func(k string) string {
		if k == ProcessTokenEnv {
			return "tok"
		}
		return ""
	}
	code := turnHook([]string{"stop"}, strings.NewReader(strings.Repeat("y", 64)), &bytes.Buffer{}, &errOut, getenv,
		func() (hookCaller, error) { t.Fatal("must not connect"); return nil, nil })
	if code != 0 || !strings.Contains(errOut.String(), "over 16 bytes") {
		t.Fatalf("code %d, stderr %q", code, errOut.String())
	}
}
